using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Boring.Tls;

/// <summary>
/// TLS termination for a server's connections, over one set of contexts they all share: a session ticket resumes on any
/// connection, and a certificate rotation reaches them all. <see cref="AcceptAsync"/> runs the handshake on the handler's
/// thread over BoringSSL memory BIOs and returns the <see cref="TlsSession"/> that carries the connection from there.
/// Kernel TLS is opt-in per direction, and handed off right after the handshake.
/// </summary>
public sealed class TlsService : IDisposable
{
    /// <summary>The one suite kTLS can derive kernel keys from.</summary>
    private const string KernelTlsSuite = "TLS_AES_128_GCM_SHA256";

    private readonly TlsOptions _options;      // what a rotation may not change
    private readonly CertificateSlot _slot;
    private readonly GCHandle _slotHandle;     // the servername callback's arg
    private readonly GCHandle _alpnHandle;     // roots the ALPN wire bytes the select callback reads
    private readonly Lock _rotation = new();   // rotations against each other and the disposal; handshakes never take it
    private readonly HandshakeTimeouts? _timeouts;

    private TlsService(TlsOptions options, CertificateSlot slot, GCHandle slotHandle, GCHandle alpnHandle)
    {
        _options = options;
        _slot = slot;
        _slotHandle = slotHandle;
        _alpnHandle = alpnHandle;
        if (options.HandshakeTimeoutMs > 0)
        {
            _timeouts = new HandshakeTimeouts(options.HandshakeTimeoutMs);
        }
    }

    /// <summary>
    /// Builds the contexts and starts the service, for every connection of a server. Refuses options that contradict each
    /// other, a certificate that can't be loaded, and kTLS without the kernel's tls module, here rather than at the first
    /// handshake.
    /// </summary>
    public static TlsService Start(TlsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // No binder validates an enum, and an undefined version would quietly resolve to the TLS 1.2 floor.
        if (!Enum.IsDefined(options.MinProtocolVersion))
        {
            throw new ArgumentException(
                $"MinProtocolVersion is {(int)options.MinProtocolVersion}, which is not one of "
                + "Default, Tls12 or Tls13. Name the floor you want rather than leaving it to be "
                + "resolved.", nameof(options));
        }

        if (options.HandshakeTimeoutMs < 0)
        {
            throw new ArgumentException(
                $"HandshakeTimeoutMs is {options.HandshakeTimeoutMs}. Zero disables the handshake "
                + "sweep; a negative value would disable it too, which is worth saying rather than "
                + "arriving at by accident.", nameof(options));
        }

        if (options.KernelRx && !options.KernelTx)
        {
            throw new ArgumentException(
                "KernelRx requires KernelTx: kTLS RX is programmed at the same handoff as TX. " +
                "Set KernelTx = true as well, or drop KernelRx.", nameof(options));
        }

        if (options.KernelTx && options.MinProtocolVersion == TlsProtocolVersion.Tls12)
        {
            throw new ArgumentException(
                "KernelTx negotiates TLS 1.3 only, so MinProtocolVersion = Tls12 cannot hold. " +
                "Drop one of the two.", nameof(options));
        }

        if (options.KernelTx && options.CipherSuites is not null
            && options.CipherSuites.Trim() != KernelTlsSuite)
        {
            throw new ArgumentException(
                $"KernelTx requires exactly {KernelTlsSuite} to derive kernel keys, so CipherSuites "
                + $"cannot ask for anything else. Set it to \"{KernelTlsSuite}\", or drop one of the two.",
                nameof(options));
        }

        // Without the module every handshake would complete, and only then fail to program kTLS.
        if (options.KernelTx)
        {
            Ktls.EnsureAvailable();
        }

        TlsCertificate defaultCertificate = new()
        {
            CertificatePath = options.CertificatePath,
            CertificatePem = options.CertificatePem,
            KeyPath = options.KeyPath,
            KeyPem = options.KeyPem,
        };

        if (options.ClientCaPath is not null && options.ClientCaPem is not null)
        {
            throw new ArgumentException(
                "At most one client CA source: set ClientCaPath or ClientCaPem, not both.", nameof(options));
        }

        // With nothing to validate against it would refuse a client that sends no certificate and accept any that sends one.
        if (options.RequireClientCertificate && options.ClientCaPath is null && options.ClientCaPem is null)
        {
            throw new ArgumentException(
                "RequireClientCertificate needs trust anchors: set ClientCaPath or ClientCaPem.", nameof(options));
        }

        byte[] alpnWire = TlsContexts.BuildAlpnWire(options.Alpn);
        GCHandle alpnHandle = GCHandle.Alloc(alpnWire);

        var slot = new CertificateSlot();
        GCHandle slotHandle = GCHandle.Alloc(slot);

        try
        {
            slot.Current = TlsContexts.Build(options, defaultCertificate, options.CertificatesByHost, alpnHandle, slotHandle);
        }
        catch
        {
            alpnHandle.Free();
            slotHandle.Free();
            throw;
        }

        return new TlsService(options, slot, slotHandle, alpnHandle);
    }

    /// <summary>The SNI names served beside the default certificate.</summary>
    public IReadOnlyCollection<string> ServerNames => _slot.Current?.ByHost?.Names ?? [];

    /// <summary>
    /// Replaces the certificates on a running server, from the next handshake on; established connections keep theirs.
    /// Everything is built before anything is published, so a failure throws and leaves the service as it was. A path in
    /// <see cref="TlsOptions.ClientCaPath"/> is read again. The replaced contexts are kept until the service is disposed,
    /// since a handshake may still be using them.
    /// </summary>
    public void ReplaceCertificates(TlsCertificate defaultCertificate,
        IReadOnlyDictionary<string, TlsCertificate>? certificatesByHost = null)
    {
        ArgumentNullException.ThrowIfNull(defaultCertificate);

        lock (_rotation)
        {
            CertificateSet? current = _slot.Current;
            ObjectDisposedException.ThrowIf(current is null, this);

            CertificateSet next = TlsContexts.Build(_options, defaultCertificate, certificatesByHost, _alpnHandle, _slotHandle);
            next.Replaced = current;
            _slot.Current = next;
        }
    }

    /// <summary>
    /// Lets go of the contexts and the handles their callbacks read: only once the server has stopped, since a handshake
    /// still running would read a freed handle. Open sessions hold their own reference to their context.
    /// </summary>
    public void Dispose()
    {
        _timeouts?.Dispose();

        lock (_rotation)
        {
            CertificateSet? set = _slot.Current;
            if (set is null)
            {
                return;
            }

            _slot.Current = null;
            for (; set is not null; set = set.Replaced)
            {
                TlsContexts.Release(set.Default, set.ByHost);
            }

            _alpnHandle.Free();
            _slotHandle.Free();
        }
    }

    /// <summary>
    /// Runs the server handshake on the handler's thread and returns the session that carries the connection from there.
    /// Application data that came with the client's last flight is in <see cref="TlsSession.DrainPlaintext"/>.
    /// </summary>
    public async ValueTask<TlsSession> AcceptAsync(TcpConnection conn)
    {
        ArgumentNullException.ThrowIfNull(conn);

        // Read once: SSL_new takes its own reference, so a rotation a moment later can't pull the context away.
        CertificateSet? current = _slot.Current;
        ObjectDisposedException.ThrowIf(current is null, this);

        nint ssl = BoringSsl.SSL_new(current.Default);
        if (ssl == 0)
        {
            throw new IOException($"SSL_new: {BoringSsl.LastError()}");
        }

        nint rbio = BoringSsl.BIO_new(BoringSsl.BIO_s_mem());
        nint wbio = BoringSsl.BIO_new(BoringSsl.BIO_s_mem());
        BoringSsl.SSL_set_bio(ssl, rbio, wbio);   // ssl owns both BIOs now
        BoringSsl.SSL_set_accept_state(ssl);

        var session = new TlsSession(ssl, rbio, wbio, conn);

        // For the keylog callback; TlsSession.Dispose frees it.
        GCHandle handle = GCHandle.Alloc(session);
        BoringSsl.SSL_set_ex_data(ssl, TlsCallbacks.SessionIndex, GCHandle.ToIntPtr(handle));
        session.AttachHandle(handle);

        HandshakeTimeouts.Entry? pending = _timeouts?.Track(conn);

        try
        {
            while (true)
            {
                int ret = BoringSsl.Accept(ssl, out int err);
                string? failure = ret != 1 && err != BoringSsl.SSL_ERROR_WANT_READ ? BoringSsl.LastError() : null;

                if (session.StageRecords() > 0)   // server flights, and a failure's alert
                {
                    await conn.FlushAsync();
                }

                if (ret == 1)
                {
                    break;
                }
                if (failure is not null)
                {
                    throw new IOException($"TLS handshake failed: {failure}");
                }

                RecvSnapshot snapshot = await conn.ReadAsync();
                bool fed = FeedInbound(conn, rbio, snapshot);

                if (snapshot.IsClosed && !fed)
                {
                    throw new IOException("connection closed during TLS handshake");
                }
            }

            if (pending is not null)
            {
                HandshakeTimeouts.Settle(pending);
            }

            session.CaptureAlpn();
            session.CapturePeerCertificate();

            // kTLS attaches only to an established socket: a client whose FIN came with its Finished keeps BoringSSL.
            bool kernel = _options.KernelTx && Ktls.Attach(conn.ClientFd);

            // kTLS receive takes over at a record boundary: the records the handshake already pulled off the socket are
            // BoringSSL's, and the kernel's sequence starts after them. A record cut short is completed from the socket if
            // its rest is there; otherwise the connection stays on BoringSSL (-1).
            int handedRecords = -1;
            if (kernel && _options.KernelRx && session.ClientSecret is not null)
            {
                handedRecords = session.CountPendingRecords(out int missing);
                while (missing > 0 && TakeWaiting(conn.ClientFd, rbio, missing) > 0)
                {
                    handedRecords = session.CountPendingRecords(out missing);
                }

                if (missing > 0)
                {
                    handedRecords = -1;
                }
                conn.MarkReadable();   // what was taken above was taken past the connection's read state
            }

            // Application data that came with the client's Finished.
            try
            {
                session.DrainPending();
            }
            catch (IOException)
            {
                // A record that failed left BoringSSL's fatal alert, which goes before the handshake fails.
                if (session.StageRecords() > 0)
                {
                    await conn.FlushAsync();
                }
                throw;
            }

            if (kernel)
            {
                // The secret exists only on TLS 1.3, which the kTLS posture pins.
                byte[] secret = session.ServerSecret
                    ?? throw new IOException("TLS handshake completed but no server traffic secret was captured");
                Ktls.EnableTx(conn.ClientFd, secret);
                session.MarkTxEnabled();
            }
            else
            {
                session.ZeroSecrets();
            }

            // Not once the peer's close_notify is in: nothing more comes.
            if (handedRecords >= 0 && session.ClientSecret is not null && !session.Closed)
            {
                Ktls.EnableRx(conn.ClientFd, session.ClientSecret, (ulong)handedRecords);
                session.ClientSecret = null;   // EnableRx zeroed it
                session.MarkKernelRx();
            }
            else if (session.ClientSecret is not null)
            {
                CryptographicOperations.ZeroMemory(session.ClientSecret);
                session.ClientSecret = null;
            }

            return session;
        }
        catch
        {
            session.Dispose();   // the handle, the SSL and its BIOs
            throw;
        }
        finally
        {
            if (pending is not null)
            {
                HandshakeTimeouts.Settle(pending);
            }
        }
    }

    private static unsafe bool FeedInbound(TcpConnection conn, nint rbio, in RecvSnapshot snapshot)
    {
        bool any = false;
        while (conn.TryGetItem(snapshot, out RecvItem item))
        {
            BoringSsl.BIO_write(rbio, item.Ptr, item.Len);
            conn.ReturnBuffer(in item);
            any = true;
        }
        return any;
    }

    // Takes up to count bytes already waiting in the socket into the read BIO, without blocking.
    private static unsafe int TakeWaiting(int fd, nint rbio, int count)
    {
        byte* buffer = stackalloc byte[16 * 1024];
        long n = Native.recv(fd, buffer, (nuint)Math.Min(count, 16 * 1024), Native.MSG_DONTWAIT);
        if (n <= 0)
        {
            return 0;   // nothing waiting, or an error the connection's next read reports
        }
        BoringSsl.BIO_write(rbio, buffer, (int)n);
        return (int)n;
    }
}
