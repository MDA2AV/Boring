using System.Threading.Tasks.Sources;
using Boring.Tls;
using Boring.Utils;
using static Boring.Native;

namespace Boring;

/// <summary>
/// The read side, pulled by the reader: <see cref="ReadAsync"/> receives on the caller's own thread while the socket has
/// data, one pooled buffer per recv, and parks only once it is empty. The reactor's next edge then has the recv made on the
/// pool, which completes the read there. What arrives is taken with <see cref="TryGetItem"/> and each buffer given back with
/// <see cref="ReturnBuffer"/>; a connection holds buffers only while its handler holds what was received in them.
/// </summary>
public sealed unsafe partial class TcpConnection
{
    private const int RecvEmpty = -1, RecvEnd = 0, RecvSome = 1, StillParked = 2;

    private int _rd = Ready;   // at accept nobody knows whether data is there: the first read looks
    private int _hangUp;       // RDHUP, HUP or ERR came: a short recv no longer means the socket is drained
    private int _inputEnded;   // the peer's FIN, a receive error, or under kTLS receive its close_notify: nothing more comes
    private int _closeNotifyIn;
    private readonly SpscRecvRing _recv = new(16);
    private IRecvListener? _readListener;
    private readonly ReadOperation _readOp;

    /// <summary>When the read waiting now parked, for <see cref="TcpOptions.ReadTimeoutMs"/>.</summary>
    internal long ReadParkedMs;

    /// <summary>The kernel decrypts what this connection receives (<see cref="TlsSession.KernelRx"/>).</summary>
    internal bool KernelRx;

    /// <summary>
    /// Always false: reads are pulled, so a handler that falls behind stops the reading and TCP pushes back on the peer,
    /// rather than a queue overflowing. Kept for code written against ioxide, where it can be true.
    /// </summary>
    public bool RecvOverflowed => false;

    /// <summary>Nothing more will be received: the peer's FIN, an error, or under kTLS receive its close_notify.</summary>
    internal bool InputEnded => Volatile.Read(ref _inputEnded) != 0;

    /// <summary>Under kTLS receive, the peer's close_notify ended the input.</summary>
    internal bool CloseNotifyReceived => Volatile.Read(ref _closeNotifyIn) != 0;

    /// <summary>A read waits on the connection.</summary>
    internal bool ReadParked => Volatile.Read(ref _rd) == Parked;

    /// <summary>The size of each receive buffer: <see cref="ServerConfig.RecvBufferSize"/>.</summary>
    internal int RecvBufferSize => _buffers.BufferSize;

    /// <summary>
    /// What has arrived, or a wait for more. Take its items with <see cref="TryGetItem"/>, give each buffer back with
    /// <see cref="ReturnBuffer"/>; <see cref="RecvSnapshot.IsClosed"/> says nothing more will come after them.
    /// </summary>
    /// <remarks>
    /// Each item holds a whole receive buffer however few bytes it carries, so a handler that keeps items across reads,
    /// waiting for the rest of a message, should copy small ones out and give their buffers back.
    /// <see cref="TcpConnectionPipeReader"/> does that itself.
    /// </remarks>
    public ValueTask<RecvSnapshot> ReadAsync()
    {
        if (TryReadOrPark(_readOp, out RecvSnapshot snapshot))
        {
            return new ValueTask<RecvSnapshot>(snapshot);
        }
        return new ValueTask<RecvSnapshot>(_readOp, _readOp.Version);
    }

    /// <summary>The next item of <paramref name="snapshot"/>, in the order it arrived.</summary>
    public bool TryGetItem(in RecvSnapshot snapshot, out SpscRecvRing.Item item) => _recv.TryDequeue(snapshot.Tail, out item);

    /// <summary>Gives an item's buffer back, once what it holds is no longer needed.</summary>
    public void ReturnBuffer(in SpscRecvRing.Item item)
    {
        if (item.HasBuffer)
        {
            _buffers.Return(item.Bid);
        }
    }

    /// <summary>Takes every item of <paramref name="snapshot"/> as memory; give them back with <see cref="ReturnBuffers"/>.</summary>
    public UnmanagedMemoryManager[] GetSnapshotMemories(in RecvSnapshot snapshot)
    {
        var memories = new List<UnmanagedMemoryManager>();
        while (TryGetItem(snapshot, out SpscRecvRing.Item item))
        {
            if (item.HasBuffer)
            {
                memories.Add(item.AsMemoryManager());
            }
        }
        return [.. memories];
    }

    /// <summary>Gives back the buffers of <see cref="GetSnapshotMemories"/>.</summary>
    public void ReturnBuffers(UnmanagedMemoryManager[] memories)
    {
        foreach (UnmanagedMemoryManager memory in memories)
        {
            if (memory.Bid >= 0)
            {
                _buffers.Return(memory.Bid);
            }
        }
    }

    /// <summary>
    /// What has arrived, now: true with its snapshot, or false having parked <paramref name="listener"/>, which the read's
    /// completion then calls, on the pool thread that made it. The pipe readers park this way, without a value task of
    /// the connection's in between.
    /// </summary>
    internal bool TryReadOrPark(IRecvListener listener, out RecvSnapshot snapshot)
    {
        if (!_recv.IsEmpty || InputEnded)
        {
            snapshot = Snapshot();
            return true;
        }

        while (true)
        {
            switch (Volatile.Read(ref _rd))
            {
                case Ready:
                    if (Interlocked.CompareExchange(ref _rd, Idle, Ready) != Ready)
                    {
                        continue;
                    }
                    if (Receive() != RecvEmpty)
                    {
                        snapshot = Snapshot();
                        return true;
                    }
                    continue;   // empty: park, unless an edge came meanwhile

                case Idle:
                    listener.OnParking();
                    Volatile.Write(ref _readListener, listener);
                    Volatile.Write(ref ReadParkedMs, MonotonicMs);
                    if (Interlocked.CompareExchange(ref _rd, Parked, Idle) != Idle)
                    {
                        Volatile.Write(ref _readListener, null);
                        continue;
                    }
                    snapshot = default;
                    return false;

                case Closed:
                    snapshot = Snapshot();
                    return true;

                default:
                    throw new InvalidOperationException("A read already waits on this connection.");
            }
        }
    }

    /// <summary>Ends the read side: a read waiting ends with a closed snapshot, and later ones end at once.</summary>
    internal void EndReads()
    {
        if (Interlocked.Exchange(ref _rd, Closed) == Parked)
        {
            Interlocked.Exchange(ref _readListener, null)?.OnRecvReady(Snapshot());
        }
    }

    /// <summary>Something read the socket past this state machine (the kTLS handoff): the next read tries it.</summary>
    internal void MarkReadable() => Interlocked.CompareExchange(ref _rd, Ready, Idle);

    internal void MarkHangUp() => Volatile.Write(ref _hangUp, 1);

    private RecvSnapshot Snapshot() => new(_recv.Tail, InputEnded || Volatile.Read(ref _rd) == Closed);

    // Reactor thread: an edge for the read side. Never runs the reader: a parked one is finished on the pool.
    internal void OnReadable()
    {
        while (true)
        {
            int state = Volatile.Read(ref _rd);
            if (state == Idle)
            {
                if (Interlocked.CompareExchange(ref _rd, Ready, Idle) == Idle)
                {
                    return;
                }
            }
            else if (state == Parked)
            {
                if (!TryAddRef())
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref _rd, Delivering, Parked) == Parked)
                {
                    _reactor.Queue(_readOp);
                    return;
                }
                Release();
            }
            else
            {
                if (state == Closed && Volatile.Read(ref _handlerDone) != 0 && !InputEnded && TryAddRef())
                {
                    Drain();   // what the peer sends once the handler is gone, until its FIN
                    Release();
                }
                return;   // Ready or Delivering: the next recv comes after this edge anyway
            }
        }
    }

    // Pool thread: the recv a parked reader waits for, then the reader continues here.
    private void DeliverRead()
    {
        try
        {
            if (FinishParkedRead() != StillParked)
            {
                Interlocked.Exchange(ref _readListener, null)?.OnRecvReady(Snapshot());
            }
        }
        finally
        {
            Release();
        }
    }

    private int FinishParkedRead()
    {
        if (Interlocked.CompareExchange(ref _rd, Idle, Delivering) != Delivering)
        {
            return RecvEnd;   // ended meanwhile
        }

        while (true)
        {
            int got = Receive();
            if (got != RecvEmpty)
            {
                return got;
            }

            // Nothing after all: the same reader waits on, unless an edge came meanwhile.
            while (true)
            {
                int state = Volatile.Read(ref _rd);
                if (state == Idle)
                {
                    if (Interlocked.CompareExchange(ref _rd, Parked, Idle) == Idle)
                    {
                        return StillParked;
                    }
                }
                else if (state == Ready)
                {
                    if (Interlocked.CompareExchange(ref _rd, Idle, Ready) == Ready)
                    {
                        break;
                    }
                }
                else
                {
                    return RecvEnd;
                }
            }
        }
    }

    // Only whoever moved _rd off Ready or Delivering gets here, so there is one recv at a time.
    private int Receive()
    {
        if (_recv.IsFull)
        {
            return RecvSome;   // the handler hasn't taken what is queued: nothing more is read until it does
        }

        int bid = _buffers.Rent();
        byte* buffer = _buffers.Address(bid);
        int size = _buffers.BufferSize;

        while (true)
        {
            nint n = recv(ClientFd, buffer, (nuint)size, 0);
            if (n > 0)
            {
                _recv.TryEnqueue(new SpscRecvRing.Item { Ptr = buffer, Bid = bid, Len = (int)n, HasBuffer = true });

                // A full buffer can leave more behind, and after a hang-up a short recv can stop at the FIN: either way no
                // edge may follow, so the next read tries the socket instead of waiting for one.
                if (n == size || Volatile.Read(ref _hangUp) != 0)
                {
                    Interlocked.CompareExchange(ref _rd, Ready, Idle);
                }
                return RecvSome;
            }

            int errno = n < 0 ? Errno : 0;
            if (errno == EINTR)
            {
                continue;
            }

            _buffers.Return(bid);
            if (errno == EAGAIN)
            {
                return RecvEmpty;
            }

            // Under kTLS receive a record that isn't application data stops the recv with EIO; the peer's close_notify
            // ends the input and leaves the connection, so the handler can still answer.
            if (errno == EIO && KernelRx && Ktls.ReadCloseNotify(ClientFd))
            {
                Volatile.Write(ref _closeNotifyIn, 1);
            }

            Volatile.Write(ref _inputEnded, 1);   // the FIN (n == 0), an error, or that close_notify
            return RecvEnd;
        }
    }

    // The connection's own read: the value task ReadAsync hands out, and the pool work item that finishes it.
    private sealed class ReadOperation(TcpConnection connection) : IValueTaskSource<RecvSnapshot>, IRecvListener, IThreadPoolWorkItem
    {
        // Inline: the delivery already runs on a pool thread, so the reader continues right there.
        private ManualResetValueTaskSourceCore<RecvSnapshot> _core = new() { RunContinuationsAsynchronously = false };

        public short Version => _core.Version;

        public void OnParking() => _core.Reset();

        public void OnRecvReady(RecvSnapshot snapshot) => _core.SetResult(snapshot);

        public RecvSnapshot GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        void IThreadPoolWorkItem.Execute() => connection.DeliverRead();
    }
}
