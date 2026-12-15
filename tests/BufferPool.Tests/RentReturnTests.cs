namespace BufferPool.Tests;

/// <summary>Renting and returning on one thread: when the pool grows, which ids come out, and what it counts.</summary>
internal static class RentReturnTests
{
    public static void Register(Runner runner)
    {
        runner.Test("rent: a new pool has allocated nothing", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            Check.Equal(0, pool.SlabCount, "slabs");
            Check.Equal(0, pool.Capacity, "buffers");
            Check.Equal(0, pool.FreeCount, "free buffers");
        });

        runner.Test("rent: the first rent allocates one slab and leaves the rest of it free", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64, BuffersPerSlab = 32 });
            pool.Rent();
            Check.Equal(1, pool.SlabCount, "slabs");
            Check.Equal(32, pool.Capacity, "buffers");
            Check.Equal(31, pool.FreeCount, "free buffers");
        });

        runner.Test("rent: a slab's worth of rents takes one slab, and one more takes a second", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            Rent(pool, 64);
            Check.Equal(1, pool.SlabCount, "slabs for 64 buffers");
            Check.Equal(0, pool.FreeCount, "free buffers");
            pool.Rent();
            Check.Equal(2, pool.SlabCount, "slabs for 65 buffers");
            Check.Equal(128, pool.Capacity, "buffers");
            Check.Equal(63, pool.FreeCount, "free buffers");
        });

        runner.Test("rent: the ids held at once are all different and all within the capacity", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 16 });
            int[] ids = Rent(pool, 16 * 20 + 5);
            Check.Equal(ids.Length, ids.Distinct().Count(), "different ids");
            Check.True(ids.All(id => id >= 0 && id < pool.Capacity), "an id outside the capacity");
            Check.Equal(21, pool.SlabCount, "slabs");
        });

        runner.Test("rent: a slab's ids come lowest first, slab after slab", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 8, CoreLists = 1, CoreListCapacity = 4, TransferBatch = 2 });
            int[] ids = Rent(pool, 24);
            Check.True(ids.SequenceEqual(Enumerable.Range(0, 24)), $"ids in the order {string.Join(",", ids)}");
        });

        runner.Test("lists: the buffer returned last is the next one rented", () =>
        {
            // No thread cache, so this is the core list's own order.
            using var pool = new NativeBufferPool(new() { BufferSize = 16, CoreLists = 1, ThreadCacheSize = 0 });
            Rent(pool, 10);
            int id = pool.Rent();
            pool.Return(id);
            Check.Equal(id, pool.Rent(), "rented after a return");
            pool.Return(3);
            pool.Return(7);
            Check.Equal(7, pool.Rent(), "rented after two returns");
            Check.Equal(3, pool.Rent(), "rented after that");
        });

        runner.Test("rent: a million rents, each returned at once, never grow the pool", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            for (int i = 0; i < 1_000_000; i++)
            {
                pool.Return(pool.Rent());
            }
            Check.Equal(1, pool.SlabCount, "slabs");
            Check.Equal(pool.Capacity, pool.FreeCount, "free buffers");
        });

        runner.Test("rent: the pool grows to the most buffers held at once, and no further", () =>
        {
            const int PerSlab = 8;
            using var pool = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = PerSlab, CoreListCapacity = 4, TransferBatch = 2 });
            var random = new Random(5);
            var held = new List<int>();
            int peak = 0;
            for (int i = 0; i < 200_000; i++)
            {
                // Drifts up to about 100 held, then back down: rents a little more often than it returns while under it.
                bool rent = held.Count == 0 || random.Next(100) < (held.Count < 100 ? 55 : 45);
                if (rent)
                {
                    held.Add(pool.Rent());
                    peak = Math.Max(peak, held.Count);
                }
                else
                {
                    int at = random.Next(held.Count);
                    pool.Return(held[at]);
                    held[at] = held[^1];
                    held.RemoveAt(held.Count - 1);
                }
                Check.Equal(pool.Capacity - held.Count, pool.FreeCount, "free buffers");
            }
            Check.Equal((peak + PerSlab - 1) / PerSlab, pool.SlabCount, $"slabs for at most {peak} held at once");
        }, timeoutMs: 60_000);

        runner.Test("return: every buffer returned is free again", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            int[] ids = Rent(pool, 200);
            Check.Equal(pool.Capacity - 200, pool.FreeCount, "free buffers with 200 held");
            foreach (int id in ids)
            {
                pool.Return(id);
            }
            Check.Equal(pool.Capacity, pool.FreeCount, "free buffers with all returned");
            Check.Equal(4, pool.SlabCount, "slabs");
        });

        runner.Test("return: an id the pool never handed out is refused", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            Check.Throws<ArgumentOutOfRangeException>(() => pool.Return(0), "a return before any rent");
            pool.Rent();
            foreach (int id in new[] { -1, int.MinValue, pool.Capacity, int.MaxValue })
            {
                var refusal = Check.Throws<ArgumentOutOfRangeException>(() => pool.Return(id), $"a return of {id}");
                Check.Equal("id", refusal.ParamName, "the argument named");
            }
            Check.Equal(pool.Capacity - 1, pool.FreeCount, "free buffers");
        });

        runner.Test("lists: a full core list moves a batch to the shared list, and an empty one takes a batch back", () =>
        {
            // One core list, so every thread uses list 0, and no thread cache, so every return reaches it.
            using var pool = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 16, CoreLists = 1, CoreListCapacity = 4, TransferBatch = 2, ThreadCacheSize = 0 });
            int[] ids = Rent(pool, 16);
            Check.Equal(0, pool.CoreFreeCount(0), "in the core list with everything rented");
            Check.Equal(0, pool.SharedFreeCount, "in the shared list with everything rented");

            foreach (int id in ids)
            {
                pool.Return(id);
                Check.True(pool.CoreFreeCount(0) <= 4, $"{pool.CoreFreeCount(0)} in a core list of 4");
            }
            Check.Equal(4, pool.CoreFreeCount(0), "in the core list once all came back");
            Check.Equal(12, pool.SharedFreeCount, "in the shared list once all came back");

            Rent(pool, 5);   // four from the core list, then a batch of two from the shared list for the fifth
            Check.Equal(1, pool.CoreFreeCount(0), "in the core list after five rents");
            Check.Equal(10, pool.SharedFreeCount, "in the shared list after five rents");
        });

        runner.Test("lists: a slab's leftovers wait in the shared list, and a core list takes them a batch at a time", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 16, CoreLists = 1, CoreListCapacity = 4, TransferBatch = 3 });
            pool.Rent();
            Check.Equal(15, pool.SharedFreeCount, "in the shared list after the first rent");
            Check.Equal(0, pool.CoreFreeCount(0), "in the core list after the first rent");
            pool.Rent();
            Check.Equal(12, pool.SharedFreeCount, "in the shared list after the second rent");
            Check.Equal(2, pool.CoreFreeCount(0), "in the core list after the second rent");
        });
    }

    private static int[] Rent(NativeBufferPool pool, int count)
    {
        var ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = pool.Rent();
        }
        return ids;
    }
}
