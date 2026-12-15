namespace BufferPool.Tests;

/// <summary>What the pool does once disposed: rents refused, returns ignored, nothing left allocated.</summary>
internal static unsafe class DisposeTests
{
    public static void Register(Runner runner)
    {
        runner.Test("dispose: a rent afterwards throws", () =>
        {
            var pool = new NativeBufferPool(new() { BufferSize = 64 });
            pool.Return(pool.Rent());
            pool.Dispose();
            Check.Throws<ObjectDisposedException>(() => pool.Rent(), "a rent after dispose");
        });

        runner.Test("dispose: a rent throws on a pool disposed before it allocated anything", () =>
        {
            var pool = new NativeBufferPool(new() { BufferSize = 64 });
            pool.Dispose();
            Check.Throws<ObjectDisposedException>(() => pool.Rent(), "a rent after dispose");
        });

        runner.Test("dispose: a return afterwards is ignored, whatever the id", () =>
        {
            var pool = new NativeBufferPool(new() { BufferSize = 64 });
            int id = pool.Rent();
            pool.Dispose();
            pool.Return(id);
            pool.Return(-1);
            pool.Return(int.MaxValue);
            Check.Equal(0, pool.FreeCount, "free buffers");
        });

        runner.Test("dispose: nothing is left allocated, and no buffer has an address", () =>
        {
            var pool = new NativeBufferPool(new() { BufferSize = 64, BuffersPerSlab = 8 });
            for (int i = 0; i < 20; i++)
            {
                pool.Rent();
            }
            pool.Return(3);
            pool.Dispose();
            Check.Equal(0, pool.SlabCount, "slabs");
            Check.Equal(0, pool.Capacity, "buffers");
            Check.Equal(0, pool.FreeCount, "free buffers");
            Check.Throws<IndexOutOfRangeException>(() => pool.Address(0), "the address of a buffer after dispose");
        });

        runner.Test("dispose: twice is harmless", () =>
        {
            var pool = new NativeBufferPool(new() { BufferSize = 64 });
            pool.Rent();
            pool.Dispose();
            pool.Dispose();
            Check.Equal(0, pool.SlabCount, "slabs");
        });
    }
}
