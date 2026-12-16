using System.IO.Pipelines;

namespace Boring.Tls;

/// <summary>
/// A duplex pipe over a TLS connection. Each direction is whichever half the handshake achieved: the kernel's plaintext
/// connection pipes under kTLS, BoringSSL's decrypting and encrypting pipes otherwise. Completing the writer ends the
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

    /// <param name="connection">The accepted connection, after <see cref="TlsService.AcceptAsync"/>.</param>
    /// <param name="session">The session that handshake produced.</param>
    /// <param name="ownsSession">Whether disposing this disposes <paramref name="session"/> too.</param>
    public TlsConnectionDualPipe(TcpConnection connection, TlsSession session, bool ownsSession = true)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(session);

        _conn = connection;
        _tls = session;
        _ownsSession = ownsSession;

        if (session.KernelRx)
        {
            // Plaintext is in the receive buffers, except what the handshake decrypted, which the session holds.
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

    /// <summary>What the client sent, decrypted.</summary>
    public PipeReader Input { get; }

    /// <summary>The answer. Completing it sends what was written, then a close_notify and the FIN; the read side stays open.</summary>
    public PipeWriter Output => _writer;

    /// <summary>The connection this is a pipe over.</summary>
    public TcpConnection Connection => _conn;

    public ValueTask DisposeAsync()
    {
        // The write side first: what was written and not flushed, the close_notify, the FIN. Then a read left parked on a
        // quiet peer is released.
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
                if (_conn.ReadParked && _conn.IsLive)
                {
                    _conn.EndReads();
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
