namespace BufferPool.Tests;

/// <summary>What the options default to, and which values the pool refuses.</summary>
internal static class OptionsTests
{
    public static void Register(Runner runner)
    {
        runner.Test("options: by default 64 buffers per slab, page-aligned slabs, one cached per thread, a list per core of 32, batches of 16", () =>
        {
            var options = new NativeBufferPoolOptions { BufferSize = 100 };
            Check.Equal(64, options.BuffersPerSlab, "buffers per slab");
            Check.Equal(Environment.SystemPageSize, options.SlabAlignment, "slab alignment");
            Check.Equal(1, options.ThreadCacheSize, "thread cache size");
            Check.Equal(Environment.ProcessorCount, options.CoreLists, "core lists");
            Check.Equal(32, options.CoreListCapacity, "core list capacity");
            Check.Equal(16, options.TransferBatch, "transfer batch");
        });

        runner.Test("options: the pool reports the buffer size and slab size it was given", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 1000, BuffersPerSlab = 8 });
            Check.Equal(1000, pool.BufferSize, "buffer size");
            Check.Equal(8, pool.BuffersPerSlab, "buffers per slab");
        });

        runner.Test("options: none at all is refused", () =>
        {
            Check.Throws<ArgumentNullException>(() => new NativeBufferPool(null!), "no options");
        });

        runner.Test("options: a buffer size below one byte is refused", () =>
        {
            foreach (int size in new[] { 0, -1, int.MinValue })
            {
                Refused(new() { BufferSize = size }, nameof(NativeBufferPoolOptions.BufferSize));
            }
            Accepted(new() { BufferSize = 1 });
        });

        runner.Test("options: buffers per slab must be a power of two", () =>
        {
            foreach (int count in new[] { 0, -1, -64, 3, 48, 65, int.MaxValue })
            {
                Refused(new() { BufferSize = 8, BuffersPerSlab = count }, nameof(NativeBufferPoolOptions.BuffersPerSlab));
            }
            foreach (int count in new[] { 1, 2, 64, 1024 })
            {
                Accepted(new() { BufferSize = 8, BuffersPerSlab = count });
            }
        });

        runner.Test("options: slab alignment must be a power of two", () =>
        {
            foreach (int alignment in new[] { 0, -4096, 3, 1000, 4095 })
            {
                Refused(new() { BufferSize = 8, SlabAlignment = alignment }, nameof(NativeBufferPoolOptions.SlabAlignment));
            }
            foreach (int alignment in new[] { 1, 8, 4096, 65536 })
            {
                Accepted(new() { BufferSize = 8, SlabAlignment = alignment });
            }
        });

        runner.Test("options: a thread cache holds no buffers or more, never fewer", () =>
        {
            foreach (int size in new[] { -1, int.MinValue })
            {
                Refused(new() { BufferSize = 8, ThreadCacheSize = size }, nameof(NativeBufferPoolOptions.ThreadCacheSize));
            }
            Accepted(new() { BufferSize = 8, ThreadCacheSize = 0 });
            Accepted(new() { BufferSize = 8, ThreadCacheSize = 64 });
        });

        runner.Test("options: there must be at least one core list", () =>
        {
            foreach (int lists in new[] { 0, -1 })
            {
                Refused(new() { BufferSize = 8, CoreLists = lists }, nameof(NativeBufferPoolOptions.CoreLists));
            }
            Accepted(new() { BufferSize = 8, CoreLists = 1 });
            Accepted(new() { BufferSize = 8, CoreLists = 1000 });
        });

        runner.Test("options: a core list must hold at least one buffer", () =>
        {
            foreach (int capacity in new[] { 0, -1 })
            {
                Refused(new() { BufferSize = 8, CoreListCapacity = capacity, TransferBatch = 1 }, nameof(NativeBufferPoolOptions.CoreListCapacity));
            }
            Accepted(new() { BufferSize = 8, CoreListCapacity = 1, TransferBatch = 1 });
        });

        runner.Test("options: a transfer batch is from 1 to the core list capacity", () =>
        {
            foreach (int batch in new[] { 0, -1, 9 })
            {
                Refused(new() { BufferSize = 8, CoreListCapacity = 8, TransferBatch = batch }, nameof(NativeBufferPoolOptions.TransferBatch));
            }
            Accepted(new() { BufferSize = 8, CoreListCapacity = 8, TransferBatch = 1 });
            Accepted(new() { BufferSize = 8, CoreListCapacity = 8, TransferBatch = 8 });
        });
    }

    private static void Refused(NativeBufferPoolOptions options, string option)
    {
        var refusal = Check.Throws<ArgumentOutOfRangeException>(() => new NativeBufferPool(options), option);
        Check.Equal(option, refusal.ParamName, "the option named");
    }

    private static void Accepted(NativeBufferPoolOptions options)
    {
        using var pool = new NativeBufferPool(options);
        pool.Return(pool.Rent());
    }
}
