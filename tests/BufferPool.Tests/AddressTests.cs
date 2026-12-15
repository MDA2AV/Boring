namespace BufferPool.Tests;

/// <summary>Where buffers are: aligned slabs, buffers back to back, never overlapping, and staying put as the pool grows.</summary>
internal static unsafe class AddressTests
{
    public static void Register(Runner runner)
    {
        runner.Test("address: every slab starts on the alignment asked for", () =>
        {
            foreach (int alignment in new[] { 64, 4096, 65536 })
            {
                using var pool = new NativeBufferPool(new() { BufferSize = 100, BuffersPerSlab = 4, SlabAlignment = alignment });
                Rent(pool, 4 * 10);
                for (int slab = 0; slab < 10; slab++)
                {
                    Check.Equal(0L, (long)pool.Address(slab * 4) % alignment, $"slab {slab}'s offset from a multiple of {alignment}");
                }
            }
        });

        runner.Test("address: by default a slab starts on a page", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 100 });
            pool.Rent();
            Check.Equal(0L, (long)pool.Address(0) % Environment.SystemPageSize, "the slab's offset from a page");
        });

        runner.Test("address: a slab's buffers sit back to back, a buffer size apart", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 333, BuffersPerSlab = 16 });
            Rent(pool, 16 * 3);
            for (int slab = 0; slab < 3; slab++)
            {
                for (int place = 1; place < 16; place++)
                {
                    int id = slab * 16 + place;
                    Check.Equal(333L, pool.Address(id) - pool.Address(id - 1), $"distance from buffer {id - 1} to {id}");
                }
            }
        });

        runner.Test("address: no two buffers overlap", () =>
        {
            const int Size = 1000;
            using var pool = new NativeBufferPool(new() { BufferSize = Size, BuffersPerSlab = 8 });
            int[] ids = Rent(pool, 8 * 12);
            long[] starts = ids.Select(id => (long)pool.Address(id)).Order().ToArray();
            for (int i = 1; i < starts.Length; i++)
            {
                Check.True(starts[i] - starts[i - 1] >= Size, $"buffers {starts[i] - starts[i - 1]} bytes apart, {Size} long");
            }
        });

        runner.Test("address: every byte of every buffer keeps what was written to it", () =>
        {
            const int Size = 333;
            using var pool = new NativeBufferPool(new() { BufferSize = Size, BuffersPerSlab = 16 });
            int[] ids = Rent(pool, 200);
            foreach (int id in ids)
            {
                new Span<byte>(pool.Address(id), Size).Fill((byte)id);
            }
            foreach (int id in ids)
            {
                int stray = new Span<byte>(pool.Address(id), Size).IndexOfAnyExcept((byte)id);
                Check.Equal(-1, stray, $"the first byte of buffer {id} that changed");
            }
        });

        runner.Test("address: a buffer keeps its address and its bytes while the pool grows", () =>
        {
            // One buffer a slab, so each rent adds a slab and replaces the table of slabs.
            using var pool = new NativeBufferPool(new() { BufferSize = 256, BuffersPerSlab = 1 });
            int first = pool.Rent();
            byte* address = pool.Address(first);
            new Span<byte>(address, 256).Fill(0xA5);
            Rent(pool, 500);
            Check.Equal(501, pool.SlabCount, "slabs");
            Check.True(pool.Address(first) == address, "the first buffer moved");
            Check.Equal(-1, new Span<byte>(address, 256).IndexOfAnyExcept((byte)0xA5), "the first byte that changed");
        });

        runner.Test("address: one-byte buffers, and megabyte buffers", () =>
        {
            using (var tiny = new NativeBufferPool(new() { BufferSize = 1, BuffersPerSlab = 1024 }))
            {
                int[] ids = Rent(tiny, 3000);
                foreach (int id in ids)
                {
                    *tiny.Address(id) = (byte)id;
                }
                Check.True(ids.All(id => *tiny.Address(id) == (byte)id), "a one-byte buffer changed");
                Check.Equal(3, tiny.SlabCount, "slabs of one-byte buffers");
            }

            const int Megabyte = 1 << 20;
            using var large = new NativeBufferPool(new() { BufferSize = Megabyte, BuffersPerSlab = 4 });
            int[] big = Rent(large, 6);
            foreach (int id in big)
            {
                var buffer = new Span<byte>(large.Address(id), Megabyte);
                buffer[0] = (byte)id;
                buffer[^1] = (byte)~id;
            }
            foreach (int id in big)
            {
                var buffer = new Span<byte>(large.Address(id), Megabyte);
                Check.True(buffer[0] == (byte)id && buffer[^1] == (byte)~id, $"megabyte buffer {id} changed at an end");
            }
        });

        runner.Test("address: an id outside the pool has none", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            Check.Throws<IndexOutOfRangeException>(() => pool.Address(0), "the address of a buffer before any slab");
            pool.Rent();
            Check.Throws<IndexOutOfRangeException>(() => pool.Address(-1), "the address of buffer -1");
            Check.Throws<IndexOutOfRangeException>(() => pool.Address(pool.Capacity), "the address of the buffer past the last");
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
