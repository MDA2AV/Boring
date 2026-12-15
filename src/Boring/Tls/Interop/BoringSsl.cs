using System.Runtime.InteropServices;

namespace Boring.Tls;

/// <summary>
/// The BoringSSL surface the server uses. libssl and libcrypto ship together as one library, libioxide_boringssl.so, so
/// both names below are the same file.
/// </summary>
internal static unsafe partial class BoringSsl
{
    private const string Ssl = "libioxide_boringssl.so";
    private const string Crypto = "libioxide_boringssl.so";

    public const int SSL_FILETYPE_PEM = 1;
    public const int SSL_ERROR_WANT_READ = 2;
    public const int SSL_ERROR_WANT_WRITE = 3;
    public const int SSL_ERROR_ZERO_RETURN = 6;
    public const ushort TLS1_2_VERSION = 0x0303;
    public const ushort TLS1_3_VERSION = 0x0304;

    /// <summary>The RFC 8446 id of the one suite kTLS is programmed for.</summary>
    public const ushort TLS_AES_128_GCM_SHA256 = 0x1301;
    public const int SSL_TLSEXT_ERR_OK = 0;
    public const int SSL_TLSEXT_ERR_NOACK = 3;
    public const int TLSEXT_NAMETYPE_host_name = 0;

    public const int SSL_VERIFY_PEER = 0x01;
    public const int SSL_VERIFY_FAIL_IF_NO_PEER_CERT = 0x02;
    public const long X509_V_OK = 0;

    [LibraryImport(Ssl)] public static partial nint TLS_server_method();
    [LibraryImport(Ssl)] public static partial nint SSL_CTX_new(nint method);
    [LibraryImport(Ssl, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SSL_CTX_use_certificate_chain_file(nint ctx, string file);
    [LibraryImport(Ssl, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SSL_CTX_use_PrivateKey_file(nint ctx, string file, int type);

    [LibraryImport(Ssl)] public static partial int SSL_CTX_set_min_proto_version(nint ctx, ushort version);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_set_max_proto_version(nint ctx, ushort version);

    /// <summary>TLS 1.3 suites by id, in server preference order. An empty list means BoringSSL's own, so callers refuse empty.</summary>
    [LibraryImport(Ssl)] public static partial int SSL_CTX_set1_tls13_ciphers(nint ctx, ushort* ids, uint* flags, nuint count);

    [LibraryImport(Ssl)] public static partial nint SSL_get_cipher_by_value(ushort value);
    [LibraryImport(Ssl)] public static partial nint SSL_CIPHER_standard_name(nint cipher);

    /// <summary>The id of the TLS 1.3 suite with this RFC 8446 name, or null when this BoringSSL doesn't implement it.</summary>
    public static ushort? Tls13SuiteId(string name)
    {
        for (ushort id = 0x1301; id <= 0x1305; id++)
        {
            nint cipher = SSL_get_cipher_by_value(id);
            if (cipher != 0 && Marshal.PtrToStringUTF8(SSL_CIPHER_standard_name(cipher)) == name)
            {
                return id;
            }
        }
        return null;
    }

    [LibraryImport(Ssl, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SSL_CTX_set_cipher_list(nint ctx, string list);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_set_num_tickets(nint ctx, nuint num);

    /// <summary>Takes ownership of <paramref name="x509"/> on success.</summary>
    [LibraryImport(Ssl)] public static partial int SSL_CTX_add_extra_chain_cert(nint ctx, nint x509);

    public const uint SSL_OP_CIPHER_SERVER_PREFERENCE = 0x00400000;

    /// <summary>PEM's "no further object": an ordinary end of a bundle.</summary>
    public const int PEM_R_NO_START_LINE = 110;
    public const int ERR_LIB_PEM = 9;

    [LibraryImport(Ssl)] public static partial uint SSL_CTX_set_options(nint ctx, uint options);

    /// <summary>For contexts never published: one serving may be in use by a handshake.</summary>
    [LibraryImport(Ssl)] public static partial void SSL_CTX_free(nint ctx);

    [LibraryImport(Ssl)] public static partial void SSL_CTX_set_keylog_callback(nint ctx, nint cb);
    [LibraryImport(Ssl)] public static partial void SSL_CTX_set_alpn_select_cb(nint ctx, nint cb, nint arg);

    // SNI: the callback fires after the ClientHello is parsed and before a certificate is chosen.
    [LibraryImport(Ssl)] public static partial int SSL_CTX_set_tlsext_servername_callback(nint ctx, nint cb);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_set_tlsext_servername_arg(nint ctx, nint arg);

    [LibraryImport(Ssl)] public static partial void SSL_CTX_set_default_passwd_cb(nint ctx, nint cb);

    /// <summary>The name the client asked for, or null when it sent no SNI.</summary>
    [LibraryImport(Ssl)] public static partial nint SSL_get_servername(nint ssl, int type);

    /// <summary>Swaps the context a handshake answers from; valid in the servername callback.</summary>
    [LibraryImport(Ssl)] public static partial nint SSL_set_SSL_CTX(nint ssl, nint ctx);

    /// <summary>
    /// <see cref="SSL_VERIFY_PEER"/> asks for a client certificate; with <see cref="SSL_VERIFY_FAIL_IF_NO_PEER_CERT"/> a
    /// client sending none is refused. With no callback a chain that doesn't validate fails the handshake.
    /// </summary>
    [LibraryImport(Ssl)] public static partial void SSL_CTX_set_verify(nint ctx, int mode, nint callback);

    [LibraryImport(Ssl, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SSL_CTX_load_verify_locations(nint ctx, string? caFile, string? caPath);

    [LibraryImport(Ssl)] public static partial nint SSL_CTX_get_cert_store(nint ctx);

    [LibraryImport(Crypto)] public static partial int X509_STORE_add_cert(nint store, nint x509);

    /// <summary>The issuers named in the CertificateRequest.</summary>
    [LibraryImport(Ssl, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint SSL_load_client_CA_file(string file);

    [LibraryImport(Ssl)] public static partial void SSL_CTX_set_client_CA_list(nint ctx, nint list);

    /// <summary>Appends one issuer to the CertificateRequest's list; takes its own reference.</summary>
    [LibraryImport(Ssl)] public static partial int SSL_CTX_add_client_CA(nint ctx, nint x509);

    /// <summary>That list as it stands: a stack of X509_NAME, borrowed.</summary>
    [LibraryImport(Ssl)] public static partial nint SSL_CTX_get_client_CA_list(nint ctx);

    /// <summary>Zero when two names are the same name.</summary>
    [LibraryImport(Crypto)] public static partial int X509_NAME_cmp(nint a, nint b);

    [LibraryImport(Ssl)] private static partial nint SSL_get_peer_certificate(nint ssl);

    /// <summary>The peer's leaf certificate, borrowed: the session keeps its own reference.</summary>
    public static nint PeerCertificate(nint ssl)
    {
        nint cert = SSL_get_peer_certificate(ssl);
        X509_free(cert);
        return cert;
    }

    [LibraryImport(Ssl)] public static partial int SSL_version(nint ssl);
    [LibraryImport(Ssl)] public static partial nint SSL_get_current_cipher(nint ssl);
    [LibraryImport(Ssl)] public static partial ushort SSL_CIPHER_get_protocol_id(nint cipher);
    [LibraryImport(Crypto)] public static partial int i2d_X509(nint x509, byte** outBuf);

    /// <summary>X509_V_OK, or why the chain was rejected.</summary>
    [LibraryImport(Ssl)] public static partial long SSL_get_verify_result(nint ssl);

    [LibraryImport(Crypto)] public static partial nint X509_get_subject_name(nint x509);

    /// <summary>
    /// The one-line rendering of a DN. Pass no buffer: it then allocates the exact size, freed with <see cref="OPENSSL_free"/>;
    /// a buffer too small is filled with a truncated prefix and reported as success.
    /// </summary>
    [LibraryImport(Crypto)] public static partial nint X509_NAME_oneline(nint name, byte* buf, int size);

    [LibraryImport(Crypto)] public static partial void OPENSSL_free(nint ptr);

    /// <summary>The element at <paramref name="index"/> of a stack, borrowed, or 0 past its end.</summary>
    [LibraryImport(Crypto)] public static partial nint OPENSSL_sk_value(nint stack, nuint index);

    public const int NID_commonName = 13;

    [LibraryImport(Crypto)] public static partial int  X509_NAME_get_index_by_NID(nint name, int nid, int lastpos);
    [LibraryImport(Crypto)] public static partial nint X509_NAME_get_entry(nint name, int loc);
    [LibraryImport(Crypto)] public static partial nint X509_NAME_ENTRY_get_data(nint entry);

    /// <summary>An ASN.1 string as UTF-8, whatever its encoding. Returns the length; the caller frees what it allocates.</summary>
    [LibraryImport(Crypto)] public static partial int ASN1_STRING_to_UTF8(nint* outBuf, nint asn1Str);

    [LibraryImport(Ssl)] public static partial nint SSL_new(nint ctx);
    [LibraryImport(Ssl)] public static partial void SSL_free(nint ssl);
    [LibraryImport(Ssl)] public static partial void SSL_set_accept_state(nint ssl);
    [LibraryImport(Ssl)] public static partial void SSL_set_bio(nint ssl, nint rbio, nint wbio);
    [LibraryImport(Ssl)] private static partial int SSL_accept(nint ssl);
    [LibraryImport(Ssl)] private static partial int SSL_read(nint ssl, byte* buf, int num);
    [LibraryImport(Ssl)] private static partial int SSL_write(nint ssl, byte* buf, int num);
    [LibraryImport(Ssl)] public static partial int SSL_shutdown(nint ssl);

    // Accept, Read and Write clear the error queue, make the call and classify it, as one operation. The queue belongs to
    // the thread, a pool thread shared by every connection, and SSL_get_error consults it first: a residue another
    // connection left would be read as this one's fatal error. The raw calls are private so no caller can skip the clear.

    public static unsafe int Accept(nint ssl, out int error)
    {
        ERR_clear_error();
        int ret = SSL_accept(ssl);
        error = ret == 1 ? 0 : SSL_get_error(ssl, ret);
        return ret;
    }

    public static unsafe int Read(nint ssl, byte* buf, int num, out int error)
    {
        ERR_clear_error();
        int n = SSL_read(ssl, buf, num);
        error = n > 0 ? 0 : SSL_get_error(ssl, n);
        return n;
    }

    public static unsafe int Write(nint ssl, byte* buf, int num, out int error)
    {
        ERR_clear_error();
        int n = SSL_write(ssl, buf, num);
        error = n > 0 ? 0 : SSL_get_error(ssl, n);
        return n;
    }

    /// <summary>Whether the handshake is still running: SSL_shutdown then has nothing to say but an error.</summary>
    [LibraryImport(Ssl)] public static partial int SSL_in_init(nint ssl);

    /// <summary>Scopes sessions to this server, so a resumption offered to another one is declined.</summary>
    [LibraryImport(Ssl)] public static partial int SSL_CTX_set_session_id_context(nint ctx, byte* sid, nuint len);
    [LibraryImport(Ssl)] private static partial int SSL_get_error(nint ssl, int ret);

    /// <summary>What ALPN settled on, or nothing when the client offered none we serve.</summary>
    [LibraryImport(Ssl)] public static partial void SSL_get0_alpn_selected(nint ssl, byte** data, uint* length);

    // Per-SSL user data: the session's GCHandle, for the keylog callback.
    [LibraryImport(Ssl)] public static partial int SSL_set_ex_data(nint ssl, int idx, nint data);
    [LibraryImport(Ssl)] public static partial nint SSL_get_ex_data(nint ssl, int idx);
    [LibraryImport(Ssl)] public static partial int SSL_get_ex_new_index(long argl, nint argp, nint unused, nint dupUnused, nint freeFunc);

    [LibraryImport(Crypto)] public static partial nint BIO_new(nint type);
    [LibraryImport(Crypto)] public static partial nint BIO_s_mem();
    [LibraryImport(Crypto)] public static partial nint BIO_new_mem_buf(byte* buf, nint len);
    [LibraryImport(Crypto)] public static partial int BIO_free(nint bio);

    // PEM from memory, with no password callback.
    [LibraryImport(Crypto)] public static partial nint PEM_read_bio_X509(nint bio, nint x, nint cb, nint u);
    /// <summary>Reads TRUSTED CERTIFICATE blocks as well as CERTIFICATE ones, as a CA file is read.</summary>
    [LibraryImport(Crypto)] public static partial nint PEM_read_bio_X509_AUX(nint bio, nint x, nint cb, nint u);
    [LibraryImport(Crypto)] public static partial nint PEM_read_bio_PrivateKey(nint bio, nint pkey, nint cb, nint u);
    [LibraryImport(Crypto)] public static partial void X509_free(nint x509);
    [LibraryImport(Crypto)] public static partial void EVP_PKEY_free(nint pkey);
    [LibraryImport(Crypto)] public static partial void ERR_clear_error();
    [LibraryImport(Ssl)] public static partial int SSL_CTX_use_certificate(nint ctx, nint x509);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_use_PrivateKey(nint ctx, nint pkey);
    [LibraryImport(Ssl)] public static partial int SSL_CTX_check_private_key(nint ctx);
    [LibraryImport(Crypto)] public static partial int BIO_write(nint bio, byte* data, int dlen);
    [LibraryImport(Crypto)] public static partial int BIO_read(nint bio, byte* data, int dlen);
    [LibraryImport(Crypto)] public static partial nuint BIO_ctrl_pending(nint bio);

    /// <summary>On a memory BIO: a pointer to its buffer, without consuming it.</summary>
    public const int BIO_CTRL_INFO = 3;

    [LibraryImport(Crypto)] public static partial long BIO_ctrl(nint bio, int cmd, long larg, byte** parg);
    [LibraryImport(Crypto)] public static partial uint ERR_get_error();
    [LibraryImport(Crypto)] private static partial uint ERR_peek_error();
    [LibraryImport(Crypto)] public static partial void ERR_error_string_n(uint e, byte* buf, nuint len);

    private const int ERR_LIB_X509 = 11;
    private const int X509_R_KEY_TYPE_MISMATCH = 115;
    private const int X509_R_KEY_VALUES_MISMATCH = 116;

    /// <summary>Whether the queued error says a key doesn't belong to the certificate loaded.</summary>
    public static bool ErrorIsKeyMismatch()
    {
        uint code = ERR_peek_error();
        return (code >> 24) == ERR_LIB_X509
            && (code & 0xFFF) is X509_R_KEY_TYPE_MISMATCH or X509_R_KEY_VALUES_MISMATCH;
    }

    /// <summary>
    /// Drains the queue, and says whether it held only "no start line": the BIO ran out, rather than the read stopping on
    /// a malformed block.
    /// </summary>
    public static bool ErrorIsEndOfPem()
    {
        bool sawEnd = false;
        bool sawOther = false;

        uint code;
        while ((code = ERR_get_error()) != 0)
        {
            if ((code >> 24) == ERR_LIB_PEM && (code & 0xFFF) == PEM_R_NO_START_LINE)
            {
                sawEnd = true;
            }
            else
            {
                sawOther = true;   // keep draining: a half-read queue is the next caller's bug
            }
        }

        return sawEnd && !sawOther;
    }

    public static string LastError()
    {
        uint code = ERR_get_error();
        if (code == 0) return "no BoringSSL error";

        Span<byte> buf = stackalloc byte[256];
        string message;
        fixed (byte* p = buf)
        {
            ERR_error_string_n(code, p, (nuint)buf.Length);
            message = Marshal.PtrToStringUTF8((nint)p) ?? code.ToString();
        }

        // Drain the rest, so the next call isn't answered by stale errors.
        while (ERR_get_error() != 0)
        {
        }
        return message;
    }
}
