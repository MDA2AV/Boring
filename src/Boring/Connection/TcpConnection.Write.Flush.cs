using System.Threading.Tasks.Sources;
using Boring.Tls;
using static Boring.Native;

namespace Boring;

/// <summary>
/// The write side's sending: <see cref="FlushAsync"/> sends on the caller's thread, and when the socket is full it parks
/// and the reactor's next writable edge has the rest sent on the pool. The end of the writing, the FIN, goes after any
/// flush still out, with the TLS layer's last records or close_notify ahead of it.
/// </summary>
public sealed unsafe partial class TcpConnection
{
    private const int SendDone = 0, SendBlocked = 1, SendFailed = 2;
    private const int WriteOpen = 0, WriteEndAsked = 1, WriteEnding = 3, WriteEndDone = 2, WriteEndClaimed = 4;

    // The write side's own states: a parked flush's delivery is sending, and owns the buffer.
    private const int Sending = 5;        // no edge since it began
    private const int SendingReady = 6;   // an edge came meanwhile: it tries again before it parks

    // A flush owns the buffer: parked, queued for delivery, or its delivery sending.
    private static bool FlushOut(int state) => state is Parked or Delivering or Sending or SendingReady;

    private int _wr = Ready;
    private IFlushListener? _flushListener;
    private readonly FlushOperation _flushOp;
    private readonly EndListener _endListener;

    private int _writeEnd;
    private byte[]? _endRecords;   // BoringSSL's last records, its close_notify: sent before the FIN
    private bool _endAlert;        // under kTLS transmit: a close_notify just ahead of the FIN

    /// <summary>When the flush waiting now parked, for <see cref="ServerOptions.SendTimeoutMs"/>.</summary>
    internal long FlushParkedMs;

    /// <summary>When the FIN went out, for <see cref="ServerOptions.ReadTimeoutMs"/> once the handler is gone.</summary>
    internal long WriteEndMs;

    /// <summary>
    /// Sends what was written. Completes once the kernel has all of it, or once the connection is closed, which drops the
    /// rest; <see cref="IsClosed"/> says which.
    /// </summary>
    public ValueTask FlushAsync()
    {
        if (TryFlushOrPark(_flushOp))
        {
            return default;
        }
        return new ValueTask(_flushOp, _flushOp.Version);
    }

    /// <summary>
    /// Half-close: the peer gets a FIN once what was flushed is out, a flush still going out included, and the read side
    /// stays open. What was staged and not flushed isn't sent, and nothing may be written after it.
    /// </summary>
    public void ShutdownWrite() => EndWriteSide(records: null, alert: false);

    /// <summary>
    /// Sends now: true once all of it is out, or false having parked <paramref name="listener"/>, which the flush's
    /// completion calls on the pool thread that finished it.
    /// </summary>
    internal bool TryFlushOrPark(IFlushListener listener)
    {
        if (IsClosed || Volatile.Read(ref _writeEnd) != WriteOpen)
        {
            DropStaged();
            return true;
        }
        return SendOrPark(listener);
    }

    /// <summary>
    /// A pipe writer's completion: what it staged goes out, in the background if the socket is full, or is dropped when it
    /// faulted. The end that follows waits behind it.
    /// </summary>
    internal void SendOrDropStaged(bool send)
    {
        if (FlushOut(Volatile.Read(ref _wr)))
        {
            return;   // nothing was staged since that flush began: writing is refused meanwhile
        }
        if (!send || IsClosed || Volatile.Read(ref _writeEnd) != WriteOpen)
        {
            DropStaged();
            return;
        }
        SendOrPark(NoFlushListener.Instance);
    }

    private void DropStaged()
    {
        if (!FlushOut(Volatile.Read(ref _wr)))
        {
            ReleaseSegments();
        }
    }

    // The sending the handler's flushes and the end share.
    private bool SendOrPark(IFlushListener listener)
    {
        while (true)
        {
            int sent = SendPending();
            if (sent == SendDone)
            {
                return true;
            }
            if (sent == SendFailed)
            {
                MarkClosed();
                return true;
            }

            switch (Volatile.Read(ref _wr))
            {
                case Ready:
                    // An edge since the socket was last full, maybe an old one: try again before waiting.
                    Interlocked.CompareExchange(ref _wr, Idle, Ready);
                    continue;

                case Idle:
                    listener.OnParking();
                    Volatile.Write(ref _flushListener, listener);
                    Volatile.Write(ref FlushParkedMs, MonotonicMs);
                    if (Interlocked.CompareExchange(ref _wr, Parked, Idle) != Idle)
                    {
                        Volatile.Write(ref _flushListener, null);
                        continue;
                    }
                    return false;

                case Closed:
                    ReleaseSegments();
                    return true;

                default:
                    throw new InvalidOperationException("A flush already waits on this connection.");
            }
        }
    }

    private int SendPending()
    {
        while (_sent < _written)
        {
            nint n = SendSegments();
            if (n > 0)
            {
                _sent += (int)n;
                continue;
            }

            int errno = n < 0 ? Errno : 0;
            if (errno == EINTR)
            {
                continue;
            }
            if (errno == EAGAIN)
            {
                return SendBlocked;
            }

            ReleaseSegments();   // the peer is gone
            return SendFailed;
        }

        ReleaseSegments();
        return SendDone;
    }

    // One sendmsg of what is staged and not sent yet: an iovec per segment, from the one _sent ends in, as many as the
    // kernel takes in one call.
    private nint SendSegments()
    {
        int first = 0, skip = _sent;
        while (skip >= _segments[first].Length)
        {
            skip -= _segments[first].Length;
            first++;
        }

        int count = Math.Min(_segmentCount - first, IOV_MAX);
        iovec* iov = stackalloc iovec[count];
        for (int i = 0; i < count; i++)
        {
            ref WriteSegment segment = ref _segments[first + i];
            int offset = i == 0 ? skip : 0;
            iov[i].iov_base = segment.Ptr + offset;
            iov[i].iov_len = (nuint)(segment.Length - offset);
        }

        msghdr message = default;
        message.msg_iov = iov;
        message.msg_iovlen = (nuint)count;
        return sendmsg(ClientFd, &message, MSG_NOSIGNAL);
    }

    // Reactor thread: an edge for the write side. Never runs the flusher: a parked one is finished on the pool.
    internal void OnWritable()
    {
        while (true)
        {
            int state = Volatile.Read(ref _wr);
            if (state == Idle)
            {
                if (Interlocked.CompareExchange(ref _wr, Ready, Idle) == Idle)
                {
                    return;
                }
            }
            else if (state == Sending)
            {
                if (Interlocked.CompareExchange(ref _wr, SendingReady, Sending) == Sending)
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
                if (Interlocked.CompareExchange(ref _wr, Delivering, Parked) == Parked)
                {
                    _reactor.Queue(_flushOp);
                    return;
                }
                Release();
            }
            else
            {
                return;   // most EPOLLOUT bits land here, riding on read edges while the side is Ready
            }
        }
    }

    // Pool thread: the sends a parked flush waits for; then the flusher continues here, and an end asked for meanwhile runs.
    private void DeliverFlush()
    {
        try
        {
            if (!FinishParkedFlush())
            {
                Interlocked.Exchange(ref _flushListener, null)?.OnFlushDone();
                TryFinishEnd();
            }
        }
        finally
        {
            Release();
        }
    }

    // True when the same flusher waits on. Sending while it sends, not Idle: an end asked for meanwhile must see the
    // flush out and leave the buffer to it.
    private bool FinishParkedFlush()
    {
        if (Interlocked.CompareExchange(ref _wr, Sending, Delivering) != Delivering)
        {
            ReleaseSegments();   // ended meanwhile
            return false;
        }

        while (true)
        {
            int sent = SendPending();
            if (sent == SendFailed)
            {
                MarkClosed();
                return false;
            }

            while (true)
            {
                int state = Volatile.Read(ref _wr);
                if (state is not (Sending or SendingReady))
                {
                    ReleaseSegments();   // ended meanwhile
                    return false;
                }

                if (sent == SendDone)
                {
                    // Off Sending, an edge that came meanwhile kept as Ready.
                    if (Interlocked.CompareExchange(ref _wr, state == SendingReady ? Ready : Idle, state) == state)
                    {
                        return false;
                    }
                }
                else if (state == Sending)
                {
                    Volatile.Write(ref FlushParkedMs, MonotonicMs);
                    if (Interlocked.CompareExchange(ref _wr, Parked, Sending) == Sending)
                    {
                        return true;
                    }
                }
                else if (Interlocked.CompareExchange(ref _wr, Sending, SendingReady) == SendingReady)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Ends the writing, once: <paramref name="records"/> after what was flushed, a flush still going out included, then the
    /// kTLS close_notify if <paramref name="alert"/>, then the FIN. What was staged and not flushed is dropped; after an
    /// abort, only the FIN goes.
    /// </summary>
    internal void EndWriteSide(byte[]? records, bool alert)
    {
        if (Interlocked.CompareExchange(ref _writeEnd, WriteEndClaimed, WriteOpen) != WriteOpen)
        {
            return;
        }

        // Set before the end is asked for: a flush finishing on the pool may run it the moment it is.
        _endRecords = records;
        _endAlert = alert;
        Interlocked.Exchange(ref _writeEnd, WriteEndAsked);
        TryFinishEnd();
    }

    /// <summary>Whether the end of the writing has been asked for: nothing more may be sent ahead of it.</summary>
    internal bool WriteSideEnded => Volatile.Read(ref _writeEnd) != WriteOpen;

    // Runs the end once no flush is out; a flush's completion comes back here.
    private void TryFinishEnd()
    {
        if (Volatile.Read(ref _writeEnd) != WriteEndAsked)
        {
            return;
        }

        int state = Volatile.Read(ref _wr);
        if (FlushOut(state))
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _writeEnd, WriteEnding, WriteEndAsked) != WriteEndAsked)
        {
            return;
        }

        if (state == Closed)
        {
            FinishFin();
            return;
        }

        // No flush is out and nothing writes once the end is asked for, so the segments are the end's.
        ReleaseSegments();
        if (_endRecords is { } last)
        {
            _endRecords = null;
            Write(last);
        }

        if (SendOrPark(_endListener))
        {
            FinishFin();
        }
    }

    private void FinishFin()
    {
        if (_endAlert && Volatile.Read(ref _wr) != Closed)
        {
            Ktls.SendCloseNotify(ClientFd);
        }
        shutdown(ClientFd, SHUT_WR);
        Volatile.Write(ref WriteEndMs, MonotonicMs);
        Interlocked.Exchange(ref _writeEnd, WriteEndDone);

        // With the handler gone and the peer's input over, this end was all the socket waited for.
        if (Volatile.Read(ref _handlerDone) != 0 && InputEnded)
        {
            ReleaseSocket();
        }
    }

    // The connection's own flush: the value task FlushAsync hands out, and the pool work item that finishes a parked one.
    private sealed class FlushOperation(TcpConnection connection) : IValueTaskSource, IFlushListener, IThreadPoolWorkItem
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = false };

        public short Version => _core.Version;

        public void OnParking() => _core.Reset();

        public void OnFlushDone() => _core.SetResult(true);

        public void GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        void IThreadPoolWorkItem.Execute() => connection.DeliverFlush();
    }

    // The end's flush: when it is out, the FIN.
    private sealed class EndListener(TcpConnection connection) : IFlushListener
    {
        public void OnParking()
        {
        }

        public void OnFlushDone() => connection.FinishFin();
    }
}
