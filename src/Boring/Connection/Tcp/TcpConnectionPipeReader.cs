using System.Buffers;
using System.IO.Pipelines;
using System.Threading.Tasks.Sources;
using Boring.Utils;

namespace Boring;

/// <summary>
/// Adapts the raw <see cref="TcpConnection"/> read API to a <see cref="PipeReader"/>, allocation-free at steady state: a
/// read that waits parks this reader on the connection itself (no async state machine, and no second value-task source in
/// between), received buffers live in pooled segments on a persistent chain, and consumption trims the chain's front,
/// giving each buffer back as it is passed. Honors <c>examined</c>: when everything held has been examined, ReadAsync waits
/// for new bytes instead of returning the same data again.
/// </summary>
/// <remarks>
/// One reader at a time, on any thread. A read that fits in the room left in the last held buffer is copied there and its
/// own buffer given back at once, so what this reader holds is bounded by the bytes it holds, not by the number of reads
/// they arrived in: a peer trickling a header a byte per segment pins one buffer, not one per byte.
/// </remarks>
public sealed unsafe class TcpConnectionPipeReader : PipeReader, IValueTaskSource<ReadResult>, IRecvBufferHolder, IRecvListener
{
    // One pooled object per held buffer: sequence segment, reusable memory manager, and the item to give back.
    private sealed class Slice : ReadOnlySequenceSegment<byte>
    {
        public readonly UnmanagedMemoryManager Manager = new(null, 0);
        public SpscRecvRing.Item Item;
        public Slice? NextSlice;

        public void Set(in SpscRecvRing.Item item)
        {
            Item = item;
            Manager.Reset(item.Ptr, item.Len, item.Bid);
            Memory = Manager.Memory;
            Next = null;
            NextSlice = null;
            RunningIndex = 0;
        }

        public void Link(Slice next)
        {
            next.RunningIndex = RunningIndex + Memory.Length;
            Next = next;
            NextSlice = next;
        }

        // The tail only, between the caller's reads: copies a later read into the rest of this slice's buffer, when it
        // fits, and grows the slice over it.
        public bool TryAppend(in SpscRecvRing.Item item, int bufferSize)
        {
            int length = Item.Len;
            if (bufferSize - length < item.Len)
            {
                return false;
            }

            new ReadOnlySpan<byte>(item.Ptr, item.Len).CopyTo(new Span<byte>(Item.Ptr + length, item.Len));
            Item.Len = length + item.Len;
            Manager.Reset(Item.Ptr, Item.Len, Item.Bid);
            Memory = Manager.Memory;
            return true;
        }
    }

    private readonly TcpConnection _conn;
    private readonly int _bufferSize;   // each received item's buffer, whatever it holds

    // Held slices, oldest first. _headConsumed is the consumed prefix of the head slice; consumption never mutates
    // segments, it moves the sequence start. Ingest may grow the tail over a small read that follows it.
    private Slice? _head;
    private Slice? _tail;
    private int _headConsumed;
    private long _heldBytes;    // unconsumed bytes across the chain
    private long _examined;     // of those, how many the caller already examined

    private readonly Stack<Slice> _pool = new();
    private ReadOnlySequence<byte> _lastSequence;

    // The one value task the caller awaits, completed by the connection when a parked read completes.
    private ManualResetValueTaskSourceCore<ReadResult> _core = new() { RunContinuationsAsynchronously = false };

    private bool _completed;
    private bool _connectionClosed;
    private bool _reparking;   // OnRecvReady parks again for the same caller, whose value task stays as it is

    public TcpConnectionPipeReader(TcpConnection connection)
    {
        _conn = connection ?? throw new ArgumentNullException(nameof(connection));
        _bufferSize = connection.RecvBufferSize;

        // So the connection's end gives back what this reader took and never returned.
        _conn.BufferHolder = this;
    }

    /// <summary>Whether the connection is still the one this reader was made for: it hasn't been released.</summary>
    public bool IsValid() => _conn.IsLive;

    /// <summary>
    /// What the connection has received, or a wait for more. <paramref name="cancellationToken"/> is ignored: to end a
    /// wait, abort the connection (<see cref="CancelPendingRead"/> or <see cref="TcpConnection.Abort()"/>).
    /// </summary>
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfCompleted();

        // Unexamined bytes, or a closed connection, complete synchronously.
        if (_heldBytes > _examined || _connectionClosed)
        {
            return new ValueTask<ReadResult>(BuildResult());
        }

        // Everything held was examined: wait for new bytes. A park resets the core first (OnParking), so the version is
        // read after it.
        while (true)
        {
            if (!_conn.TryReadOrPark(this, out RecvSnapshot snapshot))
            {
                return new ValueTask<ReadResult>(this, _core.Version);
            }

            if (Ingest(snapshot) || _connectionClosed)
            {
                return new ValueTask<ReadResult>(BuildResult());
            }
            // Nothing new: arm again.
        }
    }

    void IRecvListener.OnParking()
    {
        if (!_reparking)
        {
            _core.Reset();
        }
    }

    // The parked read completed: on the pool thread that made the recv, or on the thread that ended the connection.
    void IRecvListener.OnRecvReady(RecvSnapshot snapshot)
    {
        if (!Ingest(snapshot) && !_connectionClosed)
        {
            // Nothing new: park again without completing the caller.
            _reparking = true;
            try
            {
                while (true)
                {
                    if (!_conn.TryReadOrPark(this, out snapshot))
                    {
                        return;
                    }

                    if (Ingest(snapshot) || _connectionClosed)
                    {
                        break;
                    }
                }
            }
            finally
            {
                _reparking = false;   // before the caller resumes: its next read is a new one
            }
        }

        _core.SetResult(BuildResult());
    }

    // Drains a snapshot into the chain. True if any bytes were added.
    private bool Ingest(in RecvSnapshot snapshot)
    {
        bool any = false;

        while (_conn.TryGetItem(snapshot, out SpscRecvRing.Item item))
        {
            if (!item.HasBuffer)
            {
                continue;
            }
            if (_completed)
            {
                _conn.ReturnBuffer(in item);   // a reader done with: nobody will read it
                continue;
            }

            // Room left behind the last read takes this one, and its buffer goes back now. Otherwise a caller waiting
            // for the rest of a message, examining all and consuming none, would hold a whole buffer per read.
            if (_tail is not null && _tail.TryAppend(in item, _bufferSize))
            {
                _conn.ReturnBuffer(in item);
                _heldBytes += item.Len;
                any = true;
                continue;
            }

            Slice slice = _pool.TryPop(out Slice? pooled) ? pooled : new Slice();
            slice.Set(in item);

            if (_tail == null)
            {
                _head = _tail = slice;
                _headConsumed = 0;
            }
            else
            {
                _tail.Link(slice);
                _tail = slice;
            }

            _heldBytes += item.Len;
            any = true;
        }

        if (snapshot.IsClosed)
        {
            _connectionClosed = true;
        }

        return any;
    }

    private ReadResult BuildResult()
    {
        _lastSequence = _head == null
            ? default
            : new ReadOnlySequence<byte>(_head, _headConsumed, _tail!, _tail!.Memory.Length);

        return new ReadResult(_lastSequence, isCanceled: false, _connectionClosed);
    }

    public override bool TryRead(out ReadResult result)
    {
        ThrowIfCompleted();

        if (_heldBytes > _examined || _connectionClosed)
        {
            result = BuildResult();
            return true;
        }

        result = default;
        return false;
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        if (_head == null)
        {
            return;
        }

        long consumedBytes;
        long examinedBytes;

        // One slice held, the common case, and both positions on it, from the result whose sequence starts there: each
        // offset is the index less what was already consumed, without GetOffset. Anything else takes GetOffset, which
        // refuses an index the sequence does not hold.
        Slice head = _head;
        uint unconsumed = unchecked((uint)(head.Memory.Length - _headConsumed));
        uint consumedIndex = unchecked((uint)(consumed.GetInteger() - _headConsumed));
        uint examinedIndex = unchecked((uint)(examined.GetInteger() - _headConsumed));
        if (head == _tail
            && ReferenceEquals(consumed.GetObject(), head)
            && ReferenceEquals(examined.GetObject(), head)
            && ReferenceEquals(_lastSequence.Start.GetObject(), head)
            && consumedIndex <= unconsumed
            && examinedIndex <= unconsumed)
        {
            consumedBytes = consumedIndex;
            examinedBytes = examinedIndex;
        }
        else
        {
            // GetOffset measures from the start segment, not the sequence's logical start: rebase by the sequence start, so
            // a head slice already partly consumed doesn't over-count.
            long startOffset = _lastSequence.GetOffset(_lastSequence.Start);
            consumedBytes = _lastSequence.GetOffset(consumed) - startOffset;
            examinedBytes = _lastSequence.GetOffset(examined) - startOffset;
        }

        if (examinedBytes < consumedBytes)
        {
            examinedBytes = consumedBytes;
        }

        // Trim fully consumed slices off the front; their buffers go back to the pool.
        long remaining = consumedBytes;
        while (remaining > 0 && _head != null)
        {
            int available = _head.Memory.Length - _headConsumed;

            if (remaining >= available)
            {
                _conn.ReturnBuffer(in _head.Item);

                Slice released = _head;
                _head = released.NextSlice;
                if (_head == null)
                {
                    _tail = null;
                }
                _headConsumed = 0;
                _pool.Push(released);

                remaining -= available;
            }
            else
            {
                _headConsumed += (int)remaining;
                remaining = 0;
            }
        }

        _heldBytes -= consumedBytes;
        _examined = Math.Min(examinedBytes - consumedBytes, _heldBytes);
    }

    /// <summary>Aborts the connection (<see cref="TcpConnection.Abort()"/>): a read waiting on it ends with the connection closed.</summary>
    public override void CancelPendingRead() => _conn.Abort();

    public override void Complete(Exception? exception = null)
    {
        if (_completed)
        {
            return;
        }

        ReleaseHeld();
    }

    void IRecvBufferHolder.ReleaseHeldBuffers() => ReleaseHeld();

    // Gives every held buffer back and forgets the chain. Idempotent: Complete, then the connection's end, return each
    // buffer once. Terminal, so a reader kept past its handler fails instead of reading on.
    private void ReleaseHeld()
    {
        _completed = true;
        _connectionClosed = true;
        _lastSequence = default;

        while (_head != null)
        {
            _conn.ReturnBuffer(in _head.Item);
            Slice released = _head;
            _head = released.NextSlice;
            _pool.Push(released);
        }

        _tail = null;
        _headConsumed = 0;
        _heldBytes = 0;
        _examined = 0;
    }

    private void ThrowIfCompleted()
    {
        if (_completed)
        {
            throw new InvalidOperationException("Reading is not allowed after the reader was completed.");
        }
    }

    ReadResult IValueTaskSource<ReadResult>.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<ReadResult>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<ReadResult>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
