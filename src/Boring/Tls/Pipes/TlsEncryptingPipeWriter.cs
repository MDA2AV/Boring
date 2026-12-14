using System.Buffers;
using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace Boring.Tls;

/// <summary>
/// The write half when the kernel is <b>not</b> encrypting: plaintext is staged here, BoringSSL turns it into records on
/// flush, and the records go into the connection's write buffer.
///
/// The counterpart is <see cref="TcpConnectionPipeWriter"/>, which is what a kTLS-TX connection uses - there, plaintext goes
/// straight into the buffer and the kernel makes the records on send. This class is the entire difference between the two
/// worlds on the write side, and the reason <see cref="TlsConnectionDualPipe"/> can be a composer rather than a hierarchy.
/// </summary>
/// <remarks>
/// The staging buffer is the copy kTLS avoids. SSL_write needs the plaintext contiguously, so it cannot be handed the
/// connection's buffer directly - but BIO_read afterwards writes the records straight into it, so there is exactly one extra
/// pass over the bytes, not two. Encrypting takes the session's lock, so a reader can decrypt beside it on another thread.
/// </remarks>
public sealed class TlsEncryptingPipeWriter : PipeWriter, IValueTaskSource<FlushResult>, IFlushListener
{
    private readonly TcpConnection _conn;
    private readonly TlsSession _tls;

    private byte[] _staging;
    private int _staged;
    private int _completed;

    // One flush at a time, so one reused completion serves every flush that has to wait.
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
    /// Encrypts and sends what was written. <paramref name="cancellationToken"/> is ignored: to end a wait, abort the
    /// connection (<see cref="CancelPendingFlush"/> or <see cref="TcpConnection.Abort()"/>). After <see cref="Complete"/> it
    /// sends nothing and returns completed, as a <see cref="Pipe"/>'s writer does.
    /// </summary>
    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Completed)
        {
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true));
        }

        if (_staged > 0)
        {
            _tls.WriteEncrypted(_conn, _staging.AsSpan(0, _staged));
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

    /// <summary>
    /// Ends the connection as TLS asks: a flush or read waiting on it ends as closed, then a close_notify after what was
    /// flushed, nothing more encrypted, and the FIN after the close_notify.
    /// </summary>
    public override void CancelPendingFlush() => _tls.CancelEnd();

    /// <summary>
    /// Ends the writing: what was written and not flushed is encrypted and goes out, then a close_notify, then the FIN,
    /// behind any flush still out; the read side stays open. A faulted completion drops what was staged and sends no
    /// close_notify, so a failure isn't dressed up as a whole answer: the FIN, after the fatal alert BoringSSL made if a
    /// client record failed to decrypt.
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

    // After Complete the staging buffer is back in the pool and the session may already be disposed: fail as a managed
    // exception on the offending caller.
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

        // A TLS record carries at most 16 KiB of plaintext, but a caller may stage far more than one record before
        // flushing - SSL_write splits it into records itself.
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
