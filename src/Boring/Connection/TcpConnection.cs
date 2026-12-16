using Boring.Tls;
using BufferPool;
using static Boring.Native;

namespace Boring;

/// <summary>
/// One accepted connection, served by the server's handler on the thread pool. A read or flush that can go now makes its
/// syscall on the caller's thread; one that has to wait parks, and the reactor's next readiness edge has it finished on
/// the pool, where the caller continues.
/// </summary>
/// <remarks>
/// One read and one flush can wait at a time, on different threads. Don't write while a flush waits, and don't use the
/// connection once its handler's task has ended.
/// </remarks>
public sealed unsafe partial class TcpConnection
{
    // Each side's state: who may make its next recv (send). Changed by CAS: the reactor and the caller race on it, and an
    // edge one of them overwrote would never come again.
    private const int Idle = 0;        // found empty (full), with no edge since: a caller parks
    private const int Ready = 1;       // an edge since, or not looked at yet: a caller tries the socket
    private const int Parked = 2;      // a caller waits: the next edge has its syscall made on the pool
    private const int Delivering = 3;  // that is queued or running
    private const int Closed = 4;      // ended: nothing more is done on this side

    private readonly Server _server;
    private readonly Reactor _reactor;
    private readonly NativeBufferPool _buffers;
    internal readonly int Slot;
    internal readonly uint Generation;

    // The handler's, the socket's, and one per pool delivery or other thread working the descriptor. The descriptor
    // closes at zero, so no recv, send or shutdown can reach a number the kernel has given to another connection.
    private int _refs = 2;
    private int _socketReleased;
    private int _handlerDone;
    private int _closed;
    private int _stopping;

    /// <summary>A session its application didn't dispose, disposed with the connection.</summary>
    internal TlsSession? Tls;

    /// <summary>A pipe reader holding received buffers, which the connection's end gives back if the reader didn't.</summary>
    internal IRecvBufferHolder? BufferHolder;

    internal TcpConnection(Server server, Reactor reactor, int fd, ushort listenerPort, int slot, uint generation)
    {
        _server = server;
        _reactor = reactor;
        _buffers = server.Buffers;
        ClientFd = fd;
        ListenerPort = listenerPort;
        Slot = slot;
        Generation = generation;
        _writePool = server.WriteBuffers;
        _readOp = new ReadOperation(this);
        _flushOp = new FlushOperation(this);
        _endListener = new EndListener(this);
    }

    /// <summary>The accepted socket's descriptor.</summary>
    public int ClientFd { get; }

    /// <summary>The port the connection came in on: <see cref="ServerOptions.Port"/> or one of <see cref="ServerOptions.ExtraPorts"/>.</summary>
    public ushort ListenerPort { get; }

    /// <summary>
    /// The connection has ended for its handler: <see cref="Abort"/>, a failed send, a timeout, the server's stop, or the
    /// handler's return. Reads then report the end, and what is written is dropped.
    /// </summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>The connection hasn't been released: its descriptor is still its own.</summary>
    internal bool IsLive => Volatile.Read(ref _refs) > 0;

    /// <summary>
    /// Ends the connection from outside its handler while the handler waits: the waiting read or flush ends as closed,
    /// later ones at once, and what is written is dropped. The peer gets a FIN. Over TLS no close_notify goes; cancel
    /// through the TLS pipe for one. Call it while the handler's task runs.
    /// </summary>
    public void Abort()
    {
        MarkClosed();
        EndWriteSide(records: null, alert: false);
    }

    /// <summary>Ends both sides for the handler: a read or flush waiting ends as closed, and what was staged is dropped.</summary>
    internal void MarkClosed()
    {
        Volatile.Write(ref _closed, 1);
        EndReads();
        if (Interlocked.Exchange(ref _wr, Closed) == Parked)
        {
            ReleaseSegments();      // taken from the parked flush, so the segments are ours
            Interlocked.Exchange(ref _flushListener, null)?.OnFlushDone();
            TryFinishEnd();         // an end that waited behind that flush, a completed pipe writer's: its FIN goes now
        }
    }

    /// <summary>Releases whoever waits, as <see cref="MarkClosed"/> does, but a flush going out keeps going: the TLS cancel, whose close_notify follows it.</summary>
    internal void ReleaseWaiters()
    {
        Volatile.Write(ref _closed, 1);
        EndReads();
        if (Volatile.Read(ref _wr) == Parked
            && Volatile.Read(ref _flushListener) is { } waiting
            && waiting != _endListener && waiting != NoFlushListener.Instance
            && Interlocked.CompareExchange(ref _flushListener, NoFlushListener.Instance, waiting) == waiting)
        {
            waiting.OnFlushDone();   // the end's own flush keeps its listener: the FIN follows it
        }
    }

    // On the pool: the server's stop. The connection ends as an aborted one, and its socket goes with its handler.
    internal void StopNow()
    {
        Volatile.Write(ref _stopping, 1);
        Abort();
        if (Volatile.Read(ref _handlerDone) != 0)
        {
            ReleaseSocket();
        }
    }

    // The handler's task ended: a FIN goes after what was flushed, and what the peer sends from then on is dropped. The
    // socket goes once both directions are done, the peer's FIN in and ours out; ReadTimeoutMs and SendTimeoutMs bound
    // the waits.
    private void HandlerExited()
    {
        Volatile.Write(ref _handlerDone, 1);
        Volatile.Write(ref _closed, 1);
        EndWriteSide(records: null, alert: false);
        EndReads();

        if (Volatile.Read(ref _stopping) != 0)
        {
            ReleaseSocket();
        }
        else if (InputEnded)
        {
            InputEndedAfterHandler();
        }
        else
        {
            Drain();
        }

        Release();   // the handler's
    }

    // With the handler gone, the peer's input is over: the socket goes now if the writing has ended too, otherwise when it
    // does (FinishFin). Closing it under a send still going out would cut the answer with an ordinary-looking FIN.
    private void InputEndedAfterHandler()
    {
        Interlocked.Exchange(ref _inputEnded, 1);
        if (Volatile.Read(ref _writeEnd) == WriteEndDone)
        {
            ReleaseSocket();
        }
    }

    // With the handler gone: reads and drops what the peer sends, until its FIN or an error. The caller holds a ref. A peer
    // sending past one pass's budget is cut.
    private void Drain()
    {
        const int Scratch = 4096;
        byte* scratch = stackalloc byte[Scratch];
        int budget = 256 * 1024;

        while (true)
        {
            nint n = recv(ClientFd, scratch, Scratch, 0);
            if (n > 0)
            {
                budget -= (int)n;
                if (budget <= 0)
                {
                    ReleaseSocket();
                    return;
                }
                continue;
            }

            int errno = n < 0 ? Errno : 0;
            if (errno == EINTR)
            {
                continue;
            }
            if (errno != EAGAIN)
            {
                InputEndedAfterHandler();   // the FIN, or an error
            }
            return;
        }
    }

    // The reactor's tick: a read or flush past its time, or, once the handler is gone, a send stuck or a peer that hasn't
    // closed in its time.
    internal void Sweep(long now, int readMs, int sendMs)
    {
        if (!IsLive)
        {
            return;
        }

        if (Volatile.Read(ref _handlerDone) != 0)
        {
            bool sendStuck = sendMs > 0 && Volatile.Read(ref _wr) == Parked && now - Volatile.Read(ref FlushParkedMs) > sendMs;
            bool peerSilent = readMs > 0 && Volatile.Read(ref _writeEnd) == WriteEndDone && now - Volatile.Read(ref WriteEndMs) > readMs;
            if (sendStuck || peerSilent)
            {
                ReleaseSocket();
            }
            return;
        }

        bool readStuck = readMs > 0 && Volatile.Read(ref _rd) == Parked && now - Volatile.Read(ref ReadParkedMs) > readMs;
        bool flushStuck = sendMs > 0 && Volatile.Read(ref _wr) == Parked && now - Volatile.Read(ref FlushParkedMs) > sendMs;
        if (readStuck || flushStuck)
        {
            TimeOut();
        }
    }

    /// <summary>
    /// Cuts the socket from a thread that must not run handler code, the reactor's or a timer's: what waits on it wakes
    /// through the ordinary events, on the pool, and finds it ended.
    /// </summary>
    internal void TimeOut()
    {
        if (TryAddRef())
        {
            shutdown(ClientFd, SHUT_RDWR);
            Release();
        }
    }

    internal bool TryAddRef()
    {
        int refs = Volatile.Read(ref _refs);
        while (refs > 0)
        {
            int seen = Interlocked.CompareExchange(ref _refs, refs + 1, refs);
            if (seen == refs)
            {
                return true;
            }
            refs = seen;
        }
        return false;
    }

    internal void Release()
    {
        if (Interlocked.Decrement(ref _refs) == 0)
        {
            Destroy();
        }
    }

    private void ReleaseSocket()
    {
        if (Interlocked.Exchange(ref _socketReleased, 1) == 0)
        {
            Release();
        }
    }

    // Nothing refers to the descriptor any more: give back the buffers still held, written ones staged and never sent
    // included, dispose a session nobody did, close it.
    private void Destroy()
    {
        try
        {
            ReleaseSegments();
            BufferHolder?.ReleaseHeldBuffers();
            while (_recv.TryDequeue(long.MaxValue, out RecvItem item))
            {
                ReturnBuffer(in item);
            }
            Tls?.Dispose();
        }
        finally
        {
            close(ClientFd);   // also takes it out of the epoll set
            _reactor.FreeSlot(Slot);
            _server.ConnectionEnded();
        }
    }
}
