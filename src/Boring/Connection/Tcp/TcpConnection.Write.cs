namespace Boring;

/// <summary>
/// The write side's staging: what is written lands in the connection's buffer, which grows to hold it, and
/// <see cref="FlushAsync"/> sends it. Writing is refused while a flush is out, since that flush is reading the buffer.
/// </summary>
public sealed unsafe partial class TcpConnection
{
    private byte[] _write;
    private int _written;   // staged: _write[0.._written)
    private int _sent;      // of which this much is with the kernel, during a flush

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
    internal bool HasUnflushed => Volatile.Read(ref _written) > 0 && Volatile.Read(ref _wr) is not (Parked or Delivering);

    private void ThrowIfFlushing()
    {
        if (Volatile.Read(ref _wr) is Parked or Delivering)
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

        int size = _write.Length;
        while (size - _written < needed)
        {
            size = checked(size * 2);
        }

        byte[] larger = GC.AllocateUninitializedArray<byte>(size);
        _write.AsSpan(0, _written).CopyTo(larger);
        _write = larger;
    }
}
