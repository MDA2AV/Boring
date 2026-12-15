namespace BufferPool;

/// <summary>The numbers a <see cref="NativeBufferPool"/> works with, fixed for its life.</summary>
public sealed class NativeBufferPoolOptions
{
    /// <summary>Bytes in each buffer. Every rent gets exactly this many.</summary>
    public required int BufferSize { get; init; }

    /// <summary>
    /// Buffers allocated together in one slab: the pool grows, and never shrinks, a slab at a time. A power of two, so an id
    /// splits into its slab and its place in the slab with a shift and a mask.
    /// </summary>
    public int BuffersPerSlab { get; init; } = 64;

    /// <summary>
    /// What each slab's address is a multiple of, a power of two. The page size by default, so that with a
    /// <see cref="BufferSize"/> that is a multiple of it every buffer starts on a page boundary.
    /// </summary>
    public int SlabAlignment { get; init; } = Environment.SystemPageSize;

    /// <summary>
    /// Free buffers each thread keeps for itself, taken and given back with no lock: a thread that returns a buffer and soon
    /// rents another gets the same one back. 0 turns the caches off. Up to this many per live thread wait where other
    /// threads can't reach them; a thread's are taken back once it has exited. 8 by default: enough for a thread holding
    /// several buffers at once, as a request that arrives over several receives does.
    /// </summary>
    public int ThreadCacheSize { get; init; } = 8;

    /// <summary>
    /// Free lists a thread rents from and returns to past its own cache, picked by the core it runs on. One per core by
    /// default, so threads on different cores rarely wait on the same lock.
    /// </summary>
    public int CoreLists { get; init; } = Environment.ProcessorCount;

    /// <summary>
    /// Most free buffers a core list keeps. A return to a full one first moves <see cref="TransferBatch"/> of them to the
    /// shared list, which has no limit.
    /// </summary>
    public int CoreListCapacity { get; init; } = 32;

    /// <summary>
    /// Free buffers moved at once between a core list and the shared list: an empty core list takes this many, a full one
    /// gives this many. From 1 to <see cref="CoreListCapacity"/>.
    /// </summary>
    public int TransferBatch { get; init; } = 16;
}
