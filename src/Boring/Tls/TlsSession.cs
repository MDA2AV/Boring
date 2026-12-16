using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Boring.Tls;

/// <summary>
/// A connection's TLS state once the handshake is done: BoringSSL decrypts inbound records and encrypts outbound ones,
/// except for a direction handed to the kernel. Usable from any thread: a lock keeps a decrypt and an encrypt from
/// overlapping, so a reader and a writer can run side by side.
/// </summary>
public sealed unsafe class TlsSession : IDisposable
{
    // A cap on what one decrypt produces. The ciphertext fed (one receive buffer) bounds it already; this is for a
    // pathological stream.
    private const int MaxPlaintextBytes = 8 * 1024 * 1024;

    private readonly nint _ssl;
    private readonly nint _rbio;
    private readonly nint _wbio;
    private readonly Lock _sync = new();   // one BoringSSL call at a time on this SSL
    private byte[] _plain = new byte[16 * 1024];
    private int _plainLen;
    private bool _disposed;
    private bool _closed;

    private GCHandle _handle;   // roots this session for the keylog callback, through the SSL's ex_data
    private readonly TcpConnection _conn;

    /// <summary>The TLS 1.3 server traffic secret, captured by the keylog callback for the kTLS handoff.</summary>
    internal byte[]? ServerSecret;

    /// <summary>The client traffic secret: the receive half, used only for kTLS receive.</summary>
    internal byte[]? ClientSecret;

    internal TlsSession(nint ssl, nint rbio, nint wbio, TcpConnection conn)
    {
        _ssl = ssl;
        _rbio = rbio;
        _wbio = wbio;
        _conn = conn;
        conn.Tls = this;
    }

    /// <summary>The kernel decrypts what this connection receives: reads arrive as plaintext, and <see cref="Decrypt"/> passes them through.</summary>
    public bool KernelRx { get; private set; }

    /// <summary>
    /// The kernel encrypts what this connection sends. <see cref="TlsOptions.KernelTx"/> asks for it and the end of the
    /// handshake decides. Where it is false, plaintext written to the connection directly goes out unencrypted:
    /// <see cref="Write"/> and <see cref="TlsConnectionDualPipe"/> are right either way.
    /// </summary>
    public bool KernelTx { get; private set; }

    /// <summary>The peer sent close_notify.</summary>
    public bool Closed
    {
        get => _closed || (KernelRx && _conn.CloseNotifyReceived);
        private set => _closed = value;
    }

    /// <summary>The protocol ALPN settled on, or null when the client offered none this server serves.</summary>
    public string? NegotiatedAlpn { get; private set; }

    /// <summary>
    /// The validated client certificate's subject, rendered for people; null when the client presented none. Don't
    /// authorize on a substring of it: compare <see cref="PeerCommonName"/> instead.
    /// </summary>
    public string? PeerSubject { get; private set; }

    /// <summary>
    /// The validated client certificate's common name, taken from the DN structurally: the value to authorize on, compared
    /// whole and ordinally. Null without a certificate or a CN, and for a CN holding a NUL or a control character.
    /// </summary>
    public string? PeerCommonName { get; private set; }

    /// <summary>The validated client certificate in DER, or null when the client presented none.</summary>
    public byte[]? PeerCertificateDer { get; private set; }

    /// <summary>The negotiated protocol version as its wire value: 0x0303 is TLS 1.2, 0x0304 TLS 1.3.</summary>
    public int NegotiatedProtocolVersion
    {
        get
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return BoringSsl.SSL_version(_ssl);
            }
        }
    }

    /// <summary>The negotiated suite's IANA id, as <c>TlsCipherSuite</c> numbers it; 0 if none.</summary>
    public ushort NegotiatedCipherSuiteId
    {
        get
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                nint cipher = BoringSsl.SSL_get_current_cipher(_ssl);
                return cipher == 0 ? (ushort)0 : (ushort)BoringSsl.SSL_CIPHER_get_protocol_id(cipher);
            }
        }
    }

    internal void AttachHandle(GCHandle handle) => _handle = handle;

    internal void MarkTxEnabled() => KernelTx = true;

    internal void MarkKernelRx()
    {
        KernelRx = true;
        _conn.KernelRx = true;   // the reader reads what its recv stops at
    }

    internal void CaptureAlpn()
    {
        byte* data;
        uint length;
        BoringSsl.SSL_get0_alpn_selected(_ssl, &data, &length);
        NegotiatedAlpn = data == null || length == 0
            ? null
            : System.Text.Encoding.ASCII.GetString(data, (int)length);
    }

    internal void CapturePeerCertificate()
    {
        PeerSubject = null;
        PeerCommonName = null;
        PeerCertificateDer = null;

        nint cert = BoringSsl.PeerCertificate(_ssl);
        if (cert == 0)
        {
            return;
        }

        // With SSL_VERIFY_PEER and no callback a bad chain has failed the handshake already; checked all the same.
        if (BoringSsl.SSL_get_verify_result(_ssl) != BoringSsl.X509_V_OK)
        {
            return;
        }

        nint name = BoringSsl.X509_get_subject_name(cert);
        if (name == 0)
        {
            return;
        }

        PeerSubject = RenderSubject(name);
        PeerCommonName = ExtractCommonName(name);
        PeerCertificateDer = ExportDer(cert);
    }

    private static unsafe byte[]? ExportDer(nint cert)
    {
        byte* der = null;
        int length = BoringSsl.i2d_X509(cert, &der);
        if (length <= 0 || der is null)
        {
            BoringSsl.ERR_clear_error();
            return null;
        }

        try
        {
            return new ReadOnlySpan<byte>(der, length).ToArray();
        }
        finally
        {
            BoringSsl.OPENSSL_free((nint)der);
        }
    }

    // At its full length: the buffer-taking form of X509_NAME_oneline truncates silently, which can drop the CN.
    private static string? RenderSubject(nint name)
    {
        nint rendered = BoringSsl.X509_NAME_oneline(name, null, 0);
        if (rendered == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(rendered);
        }
        finally
        {
            BoringSsl.OPENSSL_free(rendered);
        }
    }

    private static string? ExtractCommonName(nint name)
    {
        // The last CN, as X.509 consumers read a subject with several.
        int index = -1;
        for (int next = BoringSsl.X509_NAME_get_index_by_NID(name, BoringSsl.NID_commonName, -1);
             next >= 0;
             next = BoringSsl.X509_NAME_get_index_by_NID(name, BoringSsl.NID_commonName, next))
        {
            index = next;
        }

        if (index < 0)
        {
            return null;
        }

        nint entry = BoringSsl.X509_NAME_get_entry(name, index);
        if (entry == 0)
        {
            return null;
        }

        nint asn1 = BoringSsl.X509_NAME_ENTRY_get_data(entry);
        if (asn1 == 0)
        {
            return null;
        }

        nint utf8;
        int length = BoringSsl.ASN1_STRING_to_UTF8(&utf8, asn1);
        if (length < 0)
        {
            return null;
        }

        try
        {
            var span = new ReadOnlySpan<byte>((void*)utf8, length);
            if (length == 0 || span.IndexOf((byte)0) >= 0)
            {
                return null;   // empty, or a NUL that would let two consumers read two different names
            }

            string common = System.Text.Encoding.UTF8.GetString(span);

            // Refused rather than sanitized: a CR or LF would forge log lines or split a header it is copied into.
            foreach (char c in common)
            {
                if (char.IsControl(c))
                {
                    return null;
                }
            }

            return common;
        }
        finally
        {
            BoringSsl.OPENSSL_free(utf8);
        }
    }

    /// <summary>
    /// Feeds ciphertext and returns all that decrypts, valid until the next call. Empty is normal (half a record); see
    /// <see cref="Closed"/> for the peer's close_notify.
    /// </summary>
    public ReadOnlySpan<byte> Decrypt(ReadOnlySpan<byte> ciphertext)
    {
        if (KernelRx)
        {
            return ciphertext;   // the kernel decrypted it already
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _plainLen = 0;
            fixed (byte* p = ciphertext)
            {
                BoringSsl.BIO_write(_rbio, p, ciphertext.Length);
            }
            DrainPending();
            return _plain.AsSpan(0, _plainLen);
        }
    }

    /// <summary>Plaintext the handshake decrypted from the client's last flight, if any.</summary>
    public ReadOnlySpan<byte> DrainPlaintext() => _plain.AsSpan(0, _plainLen);

    // Decrypt, straight into the writer's memory: one copy fewer.
    internal int DecryptInto(ReadOnlySpan<byte> ciphertext, PipeWriter writer)
    {
        if (KernelRx)
        {
            ciphertext.CopyTo(writer.GetSpan(ciphertext.Length));
            writer.Advance(ciphertext.Length);
            return ciphertext.Length;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            fixed (byte* c = ciphertext)
            {
                BoringSsl.BIO_write(_rbio, c, ciphertext.Length);
            }

            int total = 0;
            while (true)
            {
                // What the segment has left: asking for a whole record's 16 KiB would start a segment per record.
                Span<byte> destination = writer.GetSpan();

                int n, error;
                fixed (byte* p = destination)
                {
                    n = BoringSsl.Read(_ssl, p, destination.Length, out error);
                }

                if (n > 0)
                {
                    writer.Advance(n);
                    total += n;
                    continue;
                }

                if (!ShouldKeepReading(error))
                {
                    return total;
                }
            }
        }
    }

    /// <summary>
    /// How many complete records wait in the read BIO, and how many bytes the one after them lacks: the kTLS receive
    /// handoff must start the kernel's sequence after what the handshake took. Reads the BIO without consuming it.
    /// </summary>
    internal int CountPendingRecords(out int missing)
    {
        missing = 0;

        byte* buffer;
        long available = BoringSsl.BIO_ctrl(_rbio, BoringSsl.BIO_CTRL_INFO, 0, &buffer);
        if (available <= 0 || buffer == null)
        {
            return 0;
        }

        int records = 0;
        long offset = 0;

        while (offset + 5 <= available)
        {
            // TLSCiphertext: type(1) legacy_version(2) length(2), then the record.
            int length = (buffer[offset + 3] << 8) | buffer[offset + 4];
            if (offset + 5 + length > available)
            {
                missing = (int)(offset + 5 + length - available);
                return records;
            }

            records++;
            offset += 5 + length;
        }

        missing = (int)(offset < available ? offset + 5 - available : 0);   // a cut header
        return records;
    }

    /// <summary>
    /// Stages plaintext into the connection's write buffer, right for whichever side encrypts: as it is under kTLS
    /// transmit, sealed into records here otherwise. Flush the connection to send it.
    /// </summary>
    public void Write(ReadOnlySpan<byte> plaintext)
    {
        // A no-op either way: SSL_write takes zero bytes as an error.
        if (plaintext.IsEmpty)
        {
            return;
        }

        if (KernelTx)
        {
            _conn.Write(plaintext);
            return;
        }

        WriteEncrypted(plaintext);
    }

    // Nothing on a closed connection: records then dropped would spend sequence numbers, and nothing sent after them, a
    // close_notify included, would decrypt.
    internal void WriteEncrypted(ReadOnlySpan<byte> plaintext)
    {
        if (_conn.IsClosed || plaintext.IsEmpty)
        {
            return;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            fixed (byte* p = plaintext)
            {
                if (BoringSsl.Write(_ssl, p, plaintext.Length, out _) <= 0)
                {
                    throw new IOException($"TLS encrypt failed: {BoringSsl.LastError()}");
                }
            }

            StageRecords();
        }
    }

    /// <summary>Moves the records waiting in the write BIO into the connection's write buffer; returns the bytes staged.</summary>
    internal int StageRecords()
    {
        int staged = 0;
        while (true)
        {
            int pending = (int)BoringSsl.BIO_ctrl_pending(_wbio);
            if (pending <= 0)
            {
                return staged;
            }

            // What the current segment has left, so records run on from one segment into the next with no gap.
            Span<byte> destination = _conn.GetSpan();
            int chunk = Math.Min(pending, destination.Length);

            int n;
            fixed (byte* d = destination)
            {
                n = BoringSsl.BIO_read(_wbio, d, chunk);
            }

            if (n <= 0)
            {
                return staged;
            }
            _conn.Advance(n);
            staged += n;
        }
    }

    // Classifies a non-positive read by the error the call itself reported: the error queue is the thread's, shared by
    // every connection it runs, so asking again could answer for another. False: wait for more ciphertext.
    private bool ShouldKeepReading(int err)
    {
        switch (err)
        {
            case BoringSsl.SSL_ERROR_WANT_READ:
            case BoringSsl.SSL_ERROR_WANT_WRITE:
                return false;   // the record isn't complete yet

            case BoringSsl.SSL_ERROR_ZERO_RETURN:
                Closed = true;  // close_notify
                return false;

            default:
                throw new IOException($"TLS decrypt failed (error {err}): {BoringSsl.LastError()}");
        }
    }

    // Under the lock, or by the handshake, which alone uses the session then.
    internal void DrainPending()
    {
        while (true)
        {
            if (_plain.Length - _plainLen < 4 * 1024)
            {
                if (_plain.Length >= MaxPlaintextBytes)
                {
                    throw new IOException($"TLS plaintext exceeds {MaxPlaintextBytes} bytes in one decrypt");
                }
                Array.Resize(ref _plain, Math.Min(_plain.Length * 2, MaxPlaintextBytes));
            }

            int n, error;
            fixed (byte* p = _plain)
            {
                n = BoringSsl.Read(_ssl, p + _plainLen, _plain.Length - _plainLen, out error);
            }

            if (n > 0)
            {
                _plainLen += n;
                continue;
            }

            if (!ShouldKeepReading(error))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Frees BoringSSL's state and zeroes the secrets; it sends nothing (<see cref="ShutdownWrite"/> sends the
    /// close_notify). A session not disposed is disposed with its connection. What the handshake captured stays readable.
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_conn.Tls == this)
            {
                _conn.Tls = null;
            }

            ZeroSecrets();

            BoringSsl.SSL_free(_ssl);   // frees both BIOs
            if (_handle.IsAllocated)
            {
                _handle.Free();
            }
        }
    }

    internal void ZeroSecrets()
    {
        if (ServerSecret is not null)
        {
            CryptographicOperations.ZeroMemory(ServerSecret);
            ServerSecret = null;
        }
        if (ClientSecret is not null)
        {
            CryptographicOperations.ZeroMemory(ClientSecret);
            ClientSecret = null;
        }
    }

    /// <summary>
    /// Ends the writing as TLS asks: a close_notify after what was flushed, then the FIN; the read side stays open. With
    /// something written and not flushed, that isn't sent, and no close_notify goes either, so a cut answer isn't
    /// certified whole.
    /// </summary>
    public void ShutdownWrite() => EndWrites(default, closeNotify: !_conn.HasUnflushed);

    // The one place a close_notify is made. Over BoringSSL: the plaintext not yet flushed and the close_notify, sealed now
    // and sent after what was flushed; without a close_notify, still what BoringSSL made itself (a fatal alert). Under
    // kTLS: the kernel's alert, just ahead of the FIN.
    internal void EndWrites(ReadOnlySpan<byte> unflushed, bool closeNotify)
    {
        if (!_conn.IsLive)
        {
            return;
        }

        byte[]? records = null;
        bool alert = false;
        lock (_sync)
        {
            if (!_conn.WriteSideEnded && !_disposed)
            {
                if (!KernelTx)
                {
                    // Nothing past records left unflushed, which don't go: what was sealed after them wouldn't decrypt.
                    if (!_conn.HasUnflushed)
                    {
                        records = EncryptTail(unflushed, closeNotify);
                    }
                }
                else if (closeNotify)
                {
                    // None after a fatal alert BoringSSL made, with keys the kernel doesn't have.
                    if (BoringSsl.SSL_shutdown(_ssl) >= 0)
                    {
                        alert = true;
                    }
                    else
                    {
                        BoringSsl.ERR_clear_error();
                    }
                }
            }
        }
        _conn.EndWriteSide(records, alert);
    }

    // Under the lock: what BoringSSL has left to send, or null.
    private byte[]? EncryptTail(ReadOnlySpan<byte> unflushed, bool closeNotify)
    {
        // SSL_shutdown mid-handshake would only leave an error on the thread's queue.
        if (closeNotify && BoringSsl.SSL_in_init(_ssl) == 0)
        {
            fixed (byte* p = unflushed)
            {
                if (unflushed.Length > 0 && BoringSsl.Write(_ssl, p, unflushed.Length, out _) <= 0)
                {
                    BoringSsl.ERR_clear_error();   // a failed session seals nothing more, nor a close_notify
                }
                else if (BoringSsl.SSL_shutdown(_ssl) < 0)
                {
                    BoringSsl.ERR_clear_error();   // the plaintext's records still go, without a close_notify
                }
            }
        }

        int pending = (int)BoringSsl.BIO_ctrl_pending(_wbio);
        if (pending <= 0)
        {
            return null;
        }

        byte[] records = GC.AllocateUninitializedArray<byte>(pending);
        int n;
        fixed (byte* r = records)
        {
            n = BoringSsl.BIO_read(_wbio, r, pending);
        }
        return n == pending ? records : null;
    }

    // A TLS pipe's cancel, from any thread: what waits returns as closed, then a close_notify after what was flushed, and
    // the FIN.
    internal void CancelEnd()
    {
        _conn.ReleaseWaiters();
        EndWrites(default, closeNotify: !_conn.HasUnflushed);
    }
}
