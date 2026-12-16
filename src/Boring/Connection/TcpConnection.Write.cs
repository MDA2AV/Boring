using System.Numerics;
using System.Runtime.InteropServices;
using BufferPool;

namespace Boring;

/// <summary>
/// The write side's staging: what is written fills segments of <see cref="ServerOptions.WriteBufferSize"/> rented from the
/// server's write pool, and <see cref="FlushAsync"/> sends them all in one sendmsg, then gives them back. Nothing is copied
/// to make room, and nothing is held between flushes. Writing is refused while a flush is out, since that flush is reading
/// the segments.
/// </summary>
public sealed unsafe partial class TcpConnection
{
    // A run of staged bytes: a segment rented from the write pool, or, for a span asked for past the pool's size, memory
    // allocated for it and freed after its flush.
    private struct WriteSegment
    {
        public byte* Ptr;
        public int Id;         // the pool's, or Unpooled
        public int Length;     // staged
        public int Capacity;
    }

    private const int Unpooled = -1;

    private readonly NativeBufferPool _writePool;
    private WriteSegment[] _segments = [];   // in order, the last one written to; the array is kept, the segments aren't
    private int _segmentCount;
    private int _written;   // staged across the segments
    private int _sent;      // of which this much is with the kernel, during a flush
    private UnmanagedMemoryManager? _writeMemory;   // what GetMemory hands out, made on its first call

    /// <summary>The bytes of write segments held now: 0 before the first write and after every flush.</summary>
    internal int WriteBytesHeld
    {
        get
        {
            int held = 0;
            for (int i = 0; i < _segmentCount; i++)
            {
                held += _segments[i].Capacity;
            }
            return held;
        }
    }

    /// <summary>Room to write at least <paramref name="sizeHint"/> bytes; <see cref="Advance"/> stages them.</summary>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ThrowIfFlushing();
        ref WriteSegment last = ref WriteSpace(sizeHint);
        _writeMemory ??= new UnmanagedMemoryManager();
        _writeMemory.Reset(last.Ptr + last.Length, last.Capacity - last.Length);
        return _writeMemory.Memory;
    }

    /// <summary>Room to write at least <paramref name="sizeHint"/> bytes; <see cref="Advance"/> stages them.</summary>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        ThrowIfFlushing();
        ref WriteSegment last = ref WriteSpace(sizeHint);
        return new Span<byte>(last.Ptr + last.Length, last.Capacity - last.Length);
    }

    /// <summary>Stages <paramref name="count"/> bytes written into the last <see cref="GetSpan"/> or <see cref="GetMemory"/>.</summary>
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        int room = _segmentCount == 0 ? 0 : _segments[_segmentCount - 1].Capacity - _segments[_segmentCount - 1].Length;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, room);
        if (count > 0)
        {
            _segments[_segmentCount - 1].Length += count;
            _written += count;
        }
    }

    /// <summary>Stages <paramref name="source"/> for the next <see cref="FlushAsync"/>, across as many segments as it takes.</summary>
    public void Write(ReadOnlySpan<byte> source)
    {
        ThrowIfFlushing();
        while (!source.IsEmpty)
        {
            ref WriteSegment last = ref WriteSpace(sizeHint: 0);
            int n = Math.Min(source.Length, last.Capacity - last.Length);
            source[..n].CopyTo(new Span<byte>(last.Ptr + last.Length, n));
            last.Length += n;
            _written += n;
            source = source[n..];
        }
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

    // The last segment, with room for at least sizeHint bytes (one, for 0), or a new one after it. What a segment left
    // behind this way has unused stays unsent.
    private ref WriteSegment WriteSpace(int sizeHint)
    {
        int needed = Math.Max(sizeHint, 1);
        if (_segmentCount > 0)
        {
            ref WriteSegment last = ref _segments[_segmentCount - 1];
            if (last.Capacity - last.Length >= needed)
            {
                return ref last;
            }
        }
        return ref AddSegment(needed);
    }

    // A pool segment, or memory of its own for more than one holds.
    private ref WriteSegment AddSegment(int needed)
    {
        if (_segmentCount == _segments.Length)
        {
            Array.Resize(ref _segments, (int)BitOperations.RoundUpToPowerOf2((uint)_segmentCount + 1));
        }

        ref WriteSegment segment = ref _segments[_segmentCount];
        if (needed <= _writePool.BufferSize)
        {
            int id = _writePool.Rent();
            segment = new WriteSegment { Ptr = _writePool.Address(id), Id = id, Capacity = _writePool.BufferSize };
        }
        else
        {
            segment = new WriteSegment { Ptr = (byte*)NativeMemory.Alloc((nuint)needed), Id = Unpooled, Capacity = needed };
        }
        _segmentCount++;
        return ref segment;
    }

    // What was staged went out, or is dropped: the segments go back, and nothing is held until the next write.
    private void ReleaseSegments()
    {
        ReturnSegments(0);
        _written = _sent = 0;
    }

    // Gives back the segments from first on, which hold nothing staged.
    private void ReturnSegments(int first)
    {
        for (int i = first; i < _segmentCount; i++)
        {
            ref WriteSegment segment = ref _segments[i];
            if (segment.Id == Unpooled)
            {
                NativeMemory.Free(segment.Ptr);
            }
            else
            {
                _writePool.Return(segment.Id);
            }
            segment = default;
        }
        _segmentCount = first;
    }
}
