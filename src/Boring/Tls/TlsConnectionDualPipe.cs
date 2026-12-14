using System.IO.Pipelines;

namespace Boring.Tls;

/// <summary>
/// A duplex pipe over a TLS connection, for the frameworks that serve from <see cref="IDuplexPipe"/>.
///
/// This composes rather than implements. Each direction has exactly two possible halves, and which one applies is not a
/// choice the caller makes - it is what the handshake actually achieved:
///
/// <code>
///                  kTLS (opt-in)                   BoringSSL (default)
///   read     TcpConnectionPipeReader         TlsDecryptingPipeReader
///   write    TcpConnectionPipeWriter         TlsEncryptingPipeWriter
/// </code>
///
/// The kTLS column is the plaintext connection's own reader and writer, given the session for the end alone: with the
/// kernel doing the crypto there is nothing else for a TLS-specific half to do. Either way, completing the writer ends the
/// writing with a close_notify, and a cancel ends the TLS layer before the connection.
/// </summary>
/// <remarks>Usable from any thread: the session's lock keeps a decrypt and an encrypt from overlapping.</remarks>
public sealed class TlsConnectionDualPipe : IDuplexPipe, IAsyncDisposable
{
    private readonly TcpConnection _conn;
    private readonly TlsSession _tls;
    private readonly bool _ownsSession;

    private readonly TlsDecryptingPipeReader? _decrypting;   // only when BoringSSL decrypts
    private readonly PipeWriter _writer;

    /// <summary>Wrap a connection whose TLS handshake has already completed (see <see cref="TlsService.AcceptAsync"/>).</summary>
    /// <param name="connection">The accepted connection, post-handshake.</param>
    /// <param name="session">The session that handshake produced.</param>
    /// <param name="ownsSession">When true (the default) disposing this also disposes <paramref name="session"/>.</param>
    public TlsConnectionDualPipe(TcpConnection connection, TlsSession session, bool ownsSession = true)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(session);

        _conn = connection;
        _tls = session;
        _ownsSession = ownsSession;

        if (session.KernelRx)
        {
            // The kernel decrypted, so plaintext is in the receive buffers and the ordinary zero-copy reader serves it. The
            // one thing it cannot know about is plaintext the HANDSHAKE decrypted - that lives in the session.
            Input = new TlsProloguePipeReader(new TcpConnectionPipeReader(connection), session.DrainPlaintext(), session);
        }
        else
        {
            _decrypting = new TlsDecryptingPipeReader(connection, session);
            Input = _decrypting;
        }

        _writer = session.KernelTx
            ? new TcpConnectionPipeWriter(connection, session)
            : new TlsEncryptingPipeWriter(connection, session);
    }

    /// <summary>Decrypted request bytes.</summary>
    public PipeReader Input { get; }

    /// <summary>
    /// Response bytes. Plaintext under kTLS TX; encrypted here otherwise. Completing it ends the writing as TLS asks
    /// (RFC 8446 6.1): what was written goes out, then a close_notify, then the FIN, and the read side stays open.
    /// </summary>
    public PipeWriter Output => _writer;

    /// <summary>The connection this is a pipe over.</summary>
    public TcpConnection Connection => _conn;

    /// <summary>Whether the connection is still the one this pipe was made for: it hasn't been released.</summary>
    public bool IsValid() => _tls.IsCurrentLife;

    public ValueTask DisposeAsync()
    {
        // Write side first: Complete() ends the writing, sending any advanced-but-unflushed plaintext, then the close_notify
        // and the FIN. The read side's disposal then releases a read left parked on a quiet peer.
        try
        {
            _writer.Complete();
        }
        finally
        {
            if (_decrypting is not null)
            {
                _decrypting.Dispose();
            }
            else
            {
                if (_conn.ReadParked && IsValid())
                {
                    _conn.EndReads();   // nothing else ends a read parked on a quiet peer
                }
                Input.Complete();
            }

            if (_ownsSession)
            {
                _tls.Dispose();
            }
        }

        return default;
    }
}
