using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Boring.Tests;

/// <summary>
/// A TLS client on the BoringSSL shim, through memory BIOs over a socket. Unlike SslStream, which reads a bare FIN as a
/// clean end, it says how the server's stream ended: with a close_notify, or without one.
/// </summary>
internal sealed unsafe class StrictTlsClient : IDisposable
{
    private const string Lib = "libioxide_boringssl.so";
    private const int SSL_ERROR_WANT_READ = 2, SSL_ERROR_ZERO_RETURN = 6;

    [DllImport(Lib)] private static extern nint TLS_client_method();
    [DllImport(Lib)] private static extern nint SSL_CTX_new(nint method);
    [DllImport(Lib)] private static extern void SSL_CTX_free(nint ctx);
    [DllImport(Lib)] private static extern void SSL_CTX_set_verify(nint ctx, int mode, nint callback);
    [DllImport(Lib)] private static extern nint SSL_new(nint ctx);
    [DllImport(Lib)] private static extern void SSL_free(nint ssl);
    [DllImport(Lib)] private static extern void SSL_set_connect_state(nint ssl);
    [DllImport(Lib)] private static extern void SSL_set_bio(nint ssl, nint rbio, nint wbio);
    [DllImport(Lib)] private static extern int SSL_do_handshake(nint ssl);
    [DllImport(Lib)] private static extern int SSL_read(nint ssl, byte* buffer, int length);
    [DllImport(Lib)] private static extern int SSL_write(nint ssl, byte* buffer, int length);
    [DllImport(Lib)] private static extern int SSL_get_error(nint ssl, int ret);
    [DllImport(Lib)] private static extern void ERR_clear_error();
    [DllImport(Lib)] private static extern nint BIO_new(nint type);
    [DllImport(Lib)] private static extern nint BIO_s_mem();
    [DllImport(Lib)] private static extern int BIO_write(nint bio, byte* data, int length);
    [DllImport(Lib)] private static extern int BIO_read(nint bio, byte* data, int length);
    [DllImport(Lib)] private static extern nuint BIO_ctrl_pending(nint bio);

    private readonly Socket _socket;
    private readonly nint _ctx;
    private readonly nint _ssl;
    private readonly nint _rbio;
    private readonly nint _wbio;
    private readonly byte[] _buffer = new byte[16 * 1024];

    public StrictTlsClient(Server server)
        : this(Client.Connect(server))
    {
    }

    /// <summary>Over a socket already connected to the server, which the client then owns.</summary>
    public StrictTlsClient(Socket socket)
    {
        _socket = socket;
        _ctx = SSL_CTX_new(TLS_client_method());
        SSL_CTX_set_verify(_ctx, 0, 0);   // the test's own certificate: nothing to verify it against
        _ssl = SSL_new(_ctx);
        _rbio = BIO_new(BIO_s_mem());
        _wbio = BIO_new(BIO_s_mem());
        SSL_set_bio(_ssl, _rbio, _wbio);
        SSL_set_connect_state(_ssl);

        while (true)
        {
            ERR_clear_error();
            int ret = SSL_do_handshake(_ssl);
            SendPending();
            if (ret == 1)
            {
                return;
            }
            if (SSL_get_error(_ssl, ret) != SSL_ERROR_WANT_READ || !Receive())
            {
                throw new IOException("the client's handshake failed");
            }
        }
    }

    /// <summary>A TCP half-close under the TLS stream: the FIN goes, with no close_notify ahead of it.</summary>
    public void ShutdownSend() => _socket.Shutdown(SocketShutdown.Send);

    public void Write(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            ERR_clear_error();
            if (SSL_write(_ssl, p, data.Length) <= 0)
            {
                throw new IOException("the client's write failed");
            }
        }
        SendPending();
    }

    /// <summary>Everything the server sends until its stream ends, and whether that end was a close_notify.</summary>
    public (byte[] Data, bool CloseNotify) ReadToEnd()
    {
        var received = new MemoryStream();
        while (true)
        {
            int n;
            fixed (byte* p = _buffer)
            {
                ERR_clear_error();
                n = SSL_read(_ssl, p, _buffer.Length);
            }

            if (n > 0)
            {
                received.Write(_buffer, 0, n);
                continue;
            }

            int error = SSL_get_error(_ssl, n);
            if (error == SSL_ERROR_ZERO_RETURN)
            {
                return (received.ToArray(), true);
            }
            if (error != SSL_ERROR_WANT_READ)
            {
                throw new IOException($"the client's read failed: {error}");
            }

            SendPending();
            if (!Receive())
            {
                return (received.ToArray(), false);   // a FIN with no close_notify before it
            }
        }
    }

    private void SendPending()
    {
        while (BIO_ctrl_pending(_wbio) > 0)
        {
            int n;
            fixed (byte* p = _buffer)
            {
                n = BIO_read(_wbio, p, _buffer.Length);
            }
            if (n <= 0)
            {
                return;
            }
            _socket.Send(_buffer, 0, n, SocketFlags.None);
        }
    }

    private bool Receive()
    {
        int n = _socket.Receive(_buffer);
        if (n == 0)
        {
            return false;
        }
        fixed (byte* p = _buffer)
        {
            BIO_write(_rbio, p, n);
        }
        return true;
    }

    public void Dispose()
    {
        SSL_free(_ssl);   // frees both BIOs
        SSL_CTX_free(_ctx);
        _socket.Dispose();
    }
}
