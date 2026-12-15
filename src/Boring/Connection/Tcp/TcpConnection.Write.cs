namespace Boring;

/// <summary>
/// The write side's staging: what is written lands in the connection's buffer, and <see cref="FlushAsync"/> sends it.
/// Writing is refused while a flush is out, since that flush is reading the buffer.
/// </summary>
/// <remarks>
/// The buffer is made on the first write, <see cref="TcpOptions.WriteSlabSize"/> bytes, and grows to hold whatever is
/// written before a flush. Once a flush has sent everything, a buffer grown past that size is let go: a keep-alive
/// connection that once sent a large answer doesn't hold its size for the rest of its life.
/// </remarks>
public sealed unsafe partial class TcpConnection
{
    private byte[] _write = [];
    private int _written;   // staged: _write[0.._written)
    private int _sent;      // of which this much is with the kernel, during a flush
    private readonly int _writeSlabSize;

    /// <summary>The write buffer's size now: 0 before the first write, and after a large answer has gone out.</summary>
    internal int WriteBufferSize => _write.Length;

    /// <summary>Room to write at least <paramref name="sizeHint"/> bytes; <see cref="Advance"/> stages them.</summary>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ThrowIfFlushing();
        MakeWriteSpace(sizeHint);
        return _write.AsMemory(_written);
    }

    /// <summary>Room to write at least <paramref name="sizeHint"/> bytes; <see cref="Advance"/> stages them.</summary>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        ThrowIfFlushing();
        MakeWriteSpace(sizeHint);
        return _write.AsSpan(_written);
    }

    /// <summary>Stages <paramref name="count"/> bytes written into the last <see cref="GetSpan"/> or <see cref="GetMemory"/>.</summary>
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _write.Length - _written);
        _written += count;
    }

    /// <summary>Stages <paramref name="source"/> for the next <see cref="FlushAsync"/>.</summary>
    public void Write(ReadOnlySpan<byte> source)
    {
        ThrowIfFlushing();
        MakeWriteSpace(source.Length);
        source.CopyTo(_write.AsSpan(_written));
        _written += source.Length;
    }

    /// <summary>What was staged and not flushed: a flush isn't out, and something is waiting for one.</summary>
    internal bool HasUnflushed => Volatile.Read(ref _written) > 0 && !FlushOut(Volatile.Read(ref _wr));

    private void ThrowIfFlushing()
    {
        if (FlushOut(Volatile.Read(ref _wr)))
        {
            throw new InvalidOperationException("Cannot write while a flush is in progress.");
        }
    }

    private void MakeWriteSpace(int sizeHint)
    {
        int needed = Math.Max(sizeHint, 1);
        if (_write.Length - _written >= needed)
        {
            return;
        }

        int size = Math.Max(_write.Length, _writeSlabSize);
        while (size - _written < needed)
        {
            size = checked(size * 2);
        }

        byte[] larger = GC.AllocateUninitializedArray<byte>(size);
        _write.AsSpan(0, _written).CopyTo(larger);
        _write = larger;
    }

    // Everything staged has gone out, so nothing in the buffer is needed: one grown past the slab goes, and the next
    // write starts over at WriteSlabSize.
    private void ShrinkWriteBuffer()
    {
        if (_write.Length > _writeSlabSize)
        {
            _write = [];
        }
    }
}
