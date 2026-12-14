using System.IO.Pipelines;
using System.Threading.Tasks.Sources;
using Boring.Tls;

namespace Boring;

/// <summary>
/// Adapts the <see cref="TcpConnection"/> write API to a <see cref="PipeWriter"/>. Writes go straight into the connection's
/// buffer, and a flush that waits parks this writer on the connection itself instead of an async state machine or a second
/// value-task source, so the adapter allocates nothing at steady state.
/// </summary>
/// <remarks>
/// <see cref="Complete"/> ends the writing on the socket, as completing a <see cref="Pipe"/>'s writer ends what its reader
/// gets: what was written goes out, the FIN after it, and the read side stays open. One writer at a time, on any thread.
/// </remarks>
public sealed class TcpConnectionPipeWriter : PipeWriter, IValueTaskSource<FlushResult>, IFlushListener
{
    private readonly TcpConnection _conn;
    private readonly TlsSession? _tls;   // the writer of a kTLS-transmit session, whose writing ends with a close_notify

    private ManualResetValueTaskSourceCore<FlushResult> _core = new() { RunContinuationsAsynchronously = false };

    private int _completed;
    private long _unflushed;

    public TcpConnectionPipeWriter(TcpConnection connection)
        : this(connection, tls: null)
    {
    }

    // TlsConnectionDualPipe's writer under kTLS transmit: the kernel makes the records, Complete sends a close_notify ahead
    // of the FIN, and a cancel ends the TLS layer before the connection.
    internal TcpConnectionPipeWriter(TcpConnection connection, TlsSession? tls)
    {
        _conn = connection ?? throw new ArgumentNullException(nameof(connection));
        _tls = tls;
    }

    /// <summary>Whether the connection is still the one this writer was made for: it hasn't been released.</summary>
    public bool IsValid() => _conn.IsLive;

    public override bool CanGetUnflushedBytes => true;

    public override long UnflushedBytes => _unflushed;

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        ThrowIfCompleted();
        return _conn.GetMemory(sizeHint);
    }

    public override Span<byte> GetSpan(int sizeHint = 0)
    {
        ThrowIfCompleted();
        return _conn.GetSpan(sizeHint);
    }

    public override void Advance(int bytes)
    {
        ThrowIfCompleted();
        _conn.Advance(bytes);   // first: a count it refuses is not counted
        _unflushed += bytes;
    }

    /// <summary>
    /// Sends what was written. <paramref name="cancellationToken"/> is ignored: to end a wait, abort the connection
    /// (<see cref="CancelPendingFlush"/> or <see cref="TcpConnection.Abort()"/>).
    /// </summary>
    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Completed)
        {
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true));
        }

        _unflushed = 0;

        if (_conn.TryFlushOrPark(this))
        {
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: Completed || _conn.IsClosed));
        }

        // The park reset the core first (OnParking), so the version is read after it.
        return new ValueTask<FlushResult>(this, _core.Version);
    }

    void IFlushListener.OnParking() => _core.Reset();

    // The parked flush completed: on the pool thread that sent the rest, or on the thread that ended the connection.
    void IFlushListener.OnFlushDone() => _core.SetResult(new FlushResult(isCanceled: false, Completed || _conn.IsClosed));

    /// <summary>
    /// Aborts the connection (<see cref="TcpConnection.Abort()"/>): a flush waiting on it ends with the connection closed.
    /// The writer of a TLS pipe under kTLS transmit ends the TLS layer first: a close_notify after what was flushed, then
    /// the FIN.
    /// </summary>
    public override void CancelPendingFlush()
    {
        if (_tls is not null)
        {
            _tls.CancelEnd();
        }
        else
        {
            _conn.Abort();
        }
    }

    /// <summary>
    /// Ends the writing on the socket: what was written and not flushed goes out, then the FIN, behind any flush still out;
    /// the read side stays open. A faulted completion sends nothing more than the FIN, so it isn't dressed up as a whole
    /// answer. Under kTLS transmit a close_notify goes ahead of the FIN, after a clean completion's bytes. Writing after it
    /// throws <see cref="InvalidOperationException"/>, as a <see cref="Pipe"/>'s writer does.
    /// </summary>
    public override void Complete(Exception? exception = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        _unflushed = 0;
        if (!IsValid())
        {
            return;
        }

        bool clean = exception is null;
        _conn.SendOrDropStaged(send: clean);
        if (_tls is not null)
        {
            _tls.EndWrites(default, closeNotify: clean);
        }
        else
        {
            _conn.ShutdownWrite();
        }
    }

    private bool Completed => Volatile.Read(ref _completed) != 0;

    private void ThrowIfCompleted()
    {
        if (Completed)
        {
            throw new InvalidOperationException("Writing is not allowed after the writer was completed.");
        }
    }

    FlushResult IValueTaskSource<FlushResult>.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<FlushResult>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<FlushResult>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
