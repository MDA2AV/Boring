using System.IO.Pipelines;
using System.Threading.Tasks.Sources;
using Boring.Tls;

namespace Boring;

/// <summary>
/// A <see cref="PipeWriter"/> over a connection's write buffer, allocation-free at steady state: writes go straight into
/// the buffer, and a flush that waits parks this writer on the connection itself.
/// </summary>
/// <remarks>One writer at a time, on any thread.</remarks>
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

    // TlsConnectionDualPipe's writer under kTLS transmit: Complete sends a close_notify before the FIN, and a cancel ends
    // the TLS layer before the connection.
    internal TcpConnectionPipeWriter(TcpConnection connection, TlsSession? tls)
    {
        _conn = connection ?? throw new ArgumentNullException(nameof(connection));
        _tls = tls;
    }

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

    /// <summary>Sends what was written. <paramref name="cancellationToken"/> is ignored: to end a wait, abort the connection.</summary>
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

        // Parking reset the core, so the version is read after.
        return new ValueTask<FlushResult>(this, _core.Version);
    }

    void IFlushListener.OnParking() => _core.Reset();

    // On the pool thread that sent the rest, or the thread that ended the connection.
    void IFlushListener.OnFlushDone() => _core.SetResult(new FlushResult(isCanceled: false, Completed || _conn.IsClosed));

    /// <summary>
    /// Aborts the connection: a flush waiting ends with it closed. Under kTLS transmit the TLS layer ends first, with a
    /// close_notify after what was flushed.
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
    /// Ends the writing: what was written and not flushed goes out, then the FIN, behind any flush still out; the read side
    /// stays open. A faulted completion sends only the FIN, so it isn't dressed up as a whole answer. Under kTLS transmit a
    /// close_notify goes before the FIN.
    /// </summary>
    public override void Complete(Exception? exception = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        _unflushed = 0;
        if (!_conn.IsLive)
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
