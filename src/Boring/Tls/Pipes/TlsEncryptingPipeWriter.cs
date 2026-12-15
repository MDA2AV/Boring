using System.Buffers;
using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace Boring.Tls;

/// <summary>
/// The write half when BoringSSL encrypts: plaintext is staged here, sealed into records on flush, and the records go into
/// the connection's write buffer. (Under kTLS transmit, <see cref="TcpConnectionPipeWriter"/> is used instead.)
/// </summary>
/// <remarks>
/// SSL_write needs the plaintext contiguous, hence the staging buffer: one copy more than kTLS. Encrypting takes the
/// session's lock, so a reader can decrypt beside it on another thread.
/// </remarks>
public sealed class TlsEncryptingPipeWriter : PipeWriter, IValueTaskSource<FlushResult>, IFlushListener
{
    private readonly TcpConnection _conn;
    private readonly TlsSession _tls;

    private byte[] _staging;
    private int _staged;
    private int _completed;

    private ManualResetValueTaskSourceCore<FlushResult> _core = new() { RunContinuationsAsynchronously = false };

    public TlsEncryptingPipeWriter(TcpConnection connection, TlsSession session)
    {
        _conn = connection ?? throw new ArgumentNullException(nameof(connection));
        _tls = session ?? throw new ArgumentNullException(nameof(session));
        _staging = ArrayPool<byte>.Shared.Rent(16 * 1024);
    }

    public override bool CanGetUnflushedBytes => true;

    public override long UnflushedBytes => _staged;

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        ThrowIfCompleted();
        Ensure(sizeHint);
        return _staging.AsMemory(_staged);
    }

    public override Span<byte> GetSpan(int sizeHint = 0)
    {
        ThrowIfCompleted();
        Ensure(sizeHint);
        return _staging.AsSpan(_staged);
    }

    public override void Advance(int bytes)
    {
        ThrowIfCompleted();
        _staged += bytes;
    }

    /// <summary>
    /// Encrypts and sends what was written. <paramref name="cancellationToken"/> is ignored: to end a wait, cancel or abort
    /// the connection. After <see cref="Complete"/> it sends nothing and returns completed.
    /// </summary>
    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Completed)
        {
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true));
        }

        if (_staged > 0)
        {
            _tls.WriteEncrypted(_staging.AsSpan(0, _staged));
            _staged = 0;
        }

        if (_conn.TryFlushOrPark(this))
        {
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: Completed || _conn.IsClosed));
        }

        return new ValueTask<FlushResult>(this, _core.Version);
    }

    void IFlushListener.OnParking() => _core.Reset();

    void IFlushListener.OnFlushDone() => _core.SetResult(new FlushResult(isCanceled: false, Completed || _conn.IsClosed));

    /// <summary>Ends the connection as TLS asks: what waits ends as closed, then a close_notify after what was flushed, then the FIN.</summary>
    public override void CancelPendingFlush() => _tls.CancelEnd();

    /// <summary>
    /// Ends the writing: what was written and not flushed is encrypted and goes out, then a close_notify and the FIN,
    /// behind any flush still out; the read side stays open. A faulted completion sends neither what was staged nor a
    /// close_notify, so a failure isn't dressed up as a whole answer.
    /// </summary>
    public override void Complete(Exception? exception = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        try
        {
            _tls.EndWrites(_staging.AsSpan(0, _staged), closeNotify: exception is null);
        }
        finally
        {
            _staged = 0;
            ArrayPool<byte>.Shared.Return(_staging);
            _staging = [];
        }
    }

    private bool Completed => Volatile.Read(ref _completed) != 0;

    private void ThrowIfCompleted()
    {
        if (Completed)
        {
            throw new InvalidOperationException("The PipeWriter is completed; no further writes are allowed.");
        }
    }

    private void Ensure(int sizeHint)
    {
        int want = Math.Max(sizeHint, 1);
        if (_staging.Length - _staged >= want)
        {
            return;
        }

        // More than a record may be staged before a flush: SSL_write splits it into records itself.
        int size = Math.Max(_staging.Length * 2, _staged + want);
        byte[] grown = ArrayPool<byte>.Shared.Rent(size);
        _staging.AsSpan(0, _staged).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_staging);
        _staging = grown;
    }

    FlushResult IValueTaskSource<FlushResult>.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<FlushResult>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<FlushResult>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
