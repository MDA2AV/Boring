using System.Runtime.InteropServices;

namespace Boring.Tls;

/// <summary>
/// The contexts in force: the default and the alternatives by name. Replaced whole by a rotation, so a handshake reads
/// one coherent set.
/// </summary>
internal sealed class CertificateSet
{
    public required nint Default { get; init; }
    public required HostTable? ByHost { get; init; }

    // The set this one replaced. A handshake may still be using it, and BoringSSL gives no way to wait that out, so it is
    // kept until the service is disposed.
    public CertificateSet? Replaced { get; set; }
}

/// <summary>What the accept path and the servername callback read, through one handle that never changes. Null once disposed.</summary>
internal sealed class CertificateSlot
{
    private CertificateSet? _current;

    public CertificateSet? Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value);
    }
}

/// <summary>The SNI names as the UTF-8 bytes they arrive as, so choosing one allocates nothing.</summary>
internal sealed class HostTable
{
    public required byte[][] NamesUtf8 { get; init; }
    public required nint[] Contexts { get; init; }
    public required string[] Names { get; init; }

    /// <summary>The context registered for this name, or 0. Case-insensitive, as DNS is.</summary>
    public nint Find(ReadOnlySpan<byte> name)
    {
        for (int i = 0; i < NamesUtf8.Length; i++)
        {
            ReadOnlySpan<byte> candidate = NamesUtf8[i];

            if (candidate.Length != name.Length)
            {
                continue;
            }

            int j = 0;
            while (j < name.Length && candidate[j] == Lower(name[j]))
            {
                j++;
            }

            if (j == name.Length)
            {
                return Contexts[i];
            }
        }

        return 0;
    }

    // ASCII only, which is all a DNS name has with a case; the configured names are folded the same way.
    internal static byte Lower(byte c) => (byte)(c is >= (byte)'A' and <= (byte)'Z' ? c - 'A' + 'a' : c);
}

/// <summary>Builds the BoringSSL contexts a <see cref="TlsService"/> serves from, at start and at every rotation alike.</summary>
internal static class TlsContexts
{
    // Scopes resumption to this server. Constant, so every context of a service, rotated ones included, accepts the
    // others' tickets.
    private static readonly byte[] SessionIdContext = "boring"u8.ToArray();

    /// <summary>The default context and one per SNI name, with the servername callback wired to the slot when there are any.</summary>
    public static CertificateSet Build(TlsOptions options, TlsCertificate defaultCertificate,
        IReadOnlyDictionary<string, TlsCertificate>? certificatesByHost, GCHandle alpnHandle, GCHandle slotHandle)
    {
        RequireOneSourceEach(defaultCertificate, "");

        nint ctx = 0;
        HostTable? byHost = null;

        try
        {
            ctx = NewContext(options, defaultCertificate, "", alpnHandle);

            byHost = BuildHostContexts(options, certificatesByHost, alpnHandle);

            if (byHost is not null)
            {
                unsafe
                {
                    // Checked: without the callback every name would silently get the default certificate.
                    delegate* unmanaged<nint, nint, nint, int> servername = &TlsCallbacks.ServerName;

                    if (BoringSsl.SSL_CTX_set_tlsext_servername_callback(ctx, (nint)servername) != 1 ||
                        BoringSsl.SSL_CTX_set_tlsext_servername_arg(ctx, GCHandle.ToIntPtr(slotHandle)) != 1)
                    {
                        throw new IOException($"could not install the SNI callback: {BoringSsl.LastError()}");
                    }
                }
            }
        }
        catch
        {
            Release(ctx, byHost);   // never published, so nothing holds them
            throw;
        }

        return new CertificateSet { Default = ctx, ByHost = byHost };
    }

    /// <summary>Drops contexts that were built and never published.</summary>
    public static void Release(nint ctx, HostTable? byHost)
    {
        if (ctx != 0)
        {
            BoringSsl.SSL_CTX_free(ctx);
        }

        foreach (nint hostCtx in byHost?.Contexts ?? [])
        {
            BoringSsl.SSL_CTX_free(hostCtx);
        }
    }

    /// <summary>The protocols as ALPN carries them, in preference order: a length byte, then the ASCII name.</summary>
    public static byte[] BuildAlpnWire(string[] protocols)
    {
        if (protocols.Length == 0)
        {
            throw new ArgumentException("At least one ALPN protocol is required.", nameof(protocols));
        }

        int total = 0;
        foreach (string protocol in protocols)
        {
            if (protocol.Length is 0 or > 255)
            {
                throw new ArgumentException($"ALPN protocol '{protocol}' must be 1..255 bytes.", nameof(protocols));
            }
            if (!System.Text.Ascii.IsValid(protocol))
            {
                throw new ArgumentException($"ALPN protocol '{protocol}' must be ASCII.", nameof(protocols));
            }
            total += 1 + protocol.Length;
        }

        var wire = new byte[total];
        int cursor = 0;
        foreach (string protocol in protocols)
        {
            wire[cursor++] = (byte)protocol.Length;
            for (int i = 0; i < protocol.Length; i++)
            {
                wire[cursor++] = (byte)protocol[i];
            }
        }
        return wire;
    }

    /// <remarks>
    /// After the servername callback swaps contexts, BoringSSL keeps what it copied from the default at SSL_new (verify
    /// mode, options, protocol versions, ticket count) and reads the rest from the new one: the certificate and key, the
    /// client anchors, the ALPN and keylog callbacks. So every host context is configured exactly as the default. The
    /// session cache and ticket keys stay the default's, so a ticket isn't bound to the name it was issued under.
    /// </remarks>
    private static HostTable? BuildHostContexts(TlsOptions options,
        IReadOnlyDictionary<string, TlsCertificate>? certificatesByHost, GCHandle alpnHandle)
    {
        if (certificatesByHost is not { Count: > 0 } certificates)
        {
            return null;
        }

        var names = new string[certificates.Count];
        var namesUtf8 = new byte[certificates.Count][];
        var contexts = new nint[certificates.Count];
        int next = 0;

        try
        {
            foreach ((string host, TlsCertificate certificate) in certificates)
            {
                if (string.IsNullOrWhiteSpace(host))
                {
                    throw new ArgumentException("A blank host cannot be asked for by SNI.");
                }

                RequireServableHost(host);

                RequireOneSourceEach(certificate, $" for '{host}'");

                // Folded as the handshake folds the name it receives (ASCII only), and checked before a context is built.
                byte[] folded = Fold(host);

                for (int i = 0; i < next; i++)
                {
                    if (namesUtf8[i].AsSpan().SequenceEqual(folded))
                    {
                        throw new ArgumentException(
                            $"Two certificates for the same host '{names[i]}': names are matched " +
                            "case-insensitively, so only the first would ever be served.");
                    }
                }

                nint hostCtx = NewContext(options, certificate, $" for '{host}'", alpnHandle);

                names[next] = System.Text.Encoding.UTF8.GetString(folded);
                namesUtf8[next] = folded;
                contexts[next] = hostCtx;
                next++;
            }
        }
        catch
        {
            for (int i = 0; i < next; i++)
            {
                BoringSsl.SSL_CTX_free(contexts[i]);
            }

            throw;
        }

        return new HostTable { Names = names, NamesUtf8 = namesUtf8, Contexts = contexts };
    }

    private static byte[] Fold(string host)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(host);

        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = HostTable.Lower(bytes[i]);
        }

        return bytes;
    }

    // One configured context, the default or a named one alike. what names the offender in errors: "" or " for 'host'".
    private static nint NewContext(TlsOptions options, TlsCertificate certificate, string what, GCHandle alpnHandle)
    {
        nint ctx = BoringSsl.SSL_CTX_new(BoringSsl.TLS_server_method());
        if (ctx == 0)
        {
            throw new IOException($"SSL_CTX_new{what}: {BoringSsl.LastError()}");
        }

        try
        {
            Configure(ctx, options, certificate, what, alpnHandle);
        }
        catch
        {
            BoringSsl.SSL_CTX_free(ctx);
            throw;
        }

        return ctx;
    }

    private static void Configure(nint ctx, TlsOptions options, TlsCertificate certificate, string what, GCHandle alpnHandle)
    {
        // Before any key is read: there is no passphrase, so an encrypted key fails to load like any other unusable one.
        unsafe
        {
            delegate* unmanaged<nint, int, int, nint, int> refuse = &TlsCallbacks.NoPassphrase;
            BoringSsl.SSL_CTX_set_default_passwd_cb(ctx, (nint)refuse);
        }

        if (options.MinProtocolVersion != TlsProtocolVersion.Default)
        {
            ushort floor = options.MinProtocolVersion == TlsProtocolVersion.Tls13
                ? BoringSsl.TLS1_3_VERSION
                : BoringSsl.TLS1_2_VERSION;

            if (BoringSsl.SSL_CTX_set_min_proto_version(ctx, floor) != 1)
            {
                throw new IOException($"set_min_proto_version{what}: {BoringSsl.LastError()}");
            }
        }

        if (options.CipherSuites is { } suites)
        {
            // Every name a TLS 1.3 suite this BoringSSL implements; empty would mean BoringSSL's defaults, as null does.
            string[] names = suites.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (names.Length == 0)
            {
                throw new IOException(
                    $"CipherSuites{what} is empty, which disables every TLS 1.3 suite. Leave it null for the default.");
            }

            ushort[] ids = new ushort[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                ids[i] = BoringSsl.Tls13SuiteId(names[i]) ?? throw new IOException(
                    $"CipherSuites{what}: '{names[i]}' is not a TLS 1.3 suite BoringSSL implements; "
                    + "TLS 1.2 ciphers go in CipherList.");
            }

            unsafe
            {
                fixed (ushort* p = ids)
                {
                    if (BoringSsl.SSL_CTX_set1_tls13_ciphers(ctx, p, null, (nuint)ids.Length) != 1)
                    {
                        throw new IOException($"set1_tls13_ciphers{what}: {BoringSsl.LastError()}");
                    }
                }
            }
        }

        if (options.CipherList is { } ciphers && BoringSsl.SSL_CTX_set_cipher_list(ctx, ciphers) != 1)
        {
            throw new IOException($"set_cipher_list{what}: {BoringSsl.LastError()}");
        }

        // A stated list is in preference order: for TLS 1.2 that needs server preference, or the client's order wins.
        if (options.CipherSuites is not null || options.CipherList is not null)
        {
            BoringSsl.SSL_CTX_set_options(ctx, BoringSsl.SSL_OP_CIPHER_SERVER_PREFERENCE);
        }

        if (options.KernelTx)
        {
            // kTLS is programmed for TLS 1.3 with AES-128-GCM only.
            unsafe
            {
                ushort aes128Gcm = BoringSsl.TLS_AES_128_GCM_SHA256;
                if (BoringSsl.SSL_CTX_set_min_proto_version(ctx, BoringSsl.TLS1_3_VERSION) != 1 ||
                    BoringSsl.SSL_CTX_set_max_proto_version(ctx, BoringSsl.TLS1_3_VERSION) != 1 ||
                    BoringSsl.SSL_CTX_set1_tls13_ciphers(ctx, &aes128Gcm, null, 1) != 1)
                {
                    throw new IOException($"kTLS posture{what}: {BoringSsl.LastError()}");
                }
            }

            // No session tickets: one would take a record sequence number the kernel's handoff doesn't account for.
            BoringSsl.SSL_CTX_set_num_tickets(ctx, 0);
        }

        LoadCertificate(ctx, certificate, what);
        ConfigureClientVerification(ctx, options);

        unsafe
        {
            fixed (byte* id = SessionIdContext)
            {
                if (BoringSsl.SSL_CTX_set_session_id_context(ctx, id, (nuint)SessionIdContext.Length) != 1)
                {
                    throw new IOException($"could not set the session id context{what}: {BoringSsl.LastError()}");
                }
            }
        }

        unsafe
        {
            // The traffic secrets are only needed for the kTLS handoff.
            if (options.KernelTx)
            {
                delegate* unmanaged<nint, nint, void> keylog = &TlsCallbacks.Keylog;
                BoringSsl.SSL_CTX_set_keylog_callback(ctx, (nint)keylog);
            }

            delegate* unmanaged<nint, nint, nint, nint, uint, nint, int> alpn = &TlsCallbacks.AlpnSelect;
            BoringSsl.SSL_CTX_set_alpn_select_cb(ctx, (nint)alpn, GCHandle.ToIntPtr(alpnHandle));
        }
    }

    // A host no client can ask for, which would cost a context and never be served.
    private static void RequireServableHost(string host)
    {
        string? why = host switch
        {
            _ when host.Contains('*')
                => "a wildcard is matched as text, not as a pattern - register each name the certificate covers",
            _ when System.Net.IPAddress.TryParse(host, out _)
                => "an IP address is not a legal SNI value (RFC 6066 3.1)",
            _ when !System.Text.Ascii.IsValid(host)
                => "a non-ASCII name is never sent - register it in its A-label (xn--) form",
            { Length: > 255 }
                => "a name over 255 bytes is longer than any DNS name",
            _ => null,
        };

        if (why is not null)
        {
            throw new ArgumentException($"The host '{host}' cannot be asked for by SNI: {why}.");
        }
    }

    private static void RequireOneSourceEach(TlsCertificate certificate, string what)
    {
        if ((certificate.CertificatePath is null) == (certificate.CertificatePem is null))
        {
            throw new ArgumentException(
                $"Exactly one certificate source{what}: set CertificatePath or CertificatePem.");
        }

        if ((certificate.KeyPath is null) == (certificate.KeyPem is null))
        {
            throw new ArgumentException(
                $"Exactly one key source{what}: set KeyPath or KeyPem.");
        }
    }

    private static unsafe void ConfigureClientVerification(nint ctx, TlsOptions options)
    {
        if (options.ClientCaPath is null && options.ClientCaPem is null)
        {
            return;
        }

        if (options.ClientCaPath is not null && ReadAfterBom(options.ClientCaPath) is { } bundle)
        {
            AddTrustAnchorsPem(ctx, System.Text.Encoding.UTF8.GetString(bundle),
                $"client CA '{options.ClientCaPath}'");
        }
        else if (options.ClientCaPath is not null)
        {
            if (BoringSsl.SSL_CTX_load_verify_locations(ctx, options.ClientCaPath, null) != 1)
            {
                throw new IOException(
                    $"could not load client CA '{options.ClientCaPath}': {BoringSsl.LastError()}");
            }

            // The issuers sent in the CertificateRequest, so a client with several certificates can pick. Failing costs
            // the hint, not the verification.
            nint names = BoringSsl.SSL_load_client_CA_file(options.ClientCaPath);
            if (names != 0)
            {
                BoringSsl.SSL_CTX_set_client_CA_list(ctx, names);
            }
            else
            {
                BoringSsl.ERR_clear_error();
            }
        }
        else
        {
            AddTrustAnchorsPem(ctx, options.ClientCaPem!, "ClientCaPem");
        }

        int mode = BoringSsl.SSL_VERIFY_PEER;
        if (options.RequireClientCertificate)
        {
            mode |= BoringSsl.SSL_VERIFY_FAIL_IF_NO_PEER_CERT;
        }

        // No callback: a chain that doesn't validate fails the handshake.
        BoringSsl.SSL_CTX_set_verify(ctx, mode, 0);
    }

    // The in-memory counterpart of load_verify_locations, hinting each issuer once as the file route does.
    private static unsafe void AddTrustAnchorsPem(nint ctx, string pem, string source)
    {
        nint store = BoringSsl.SSL_CTX_get_cert_store(ctx);
        if (store == 0)
        {
            throw new IOException($"SSL_CTX_get_cert_store: {BoringSsl.LastError()}");
        }

        // BoringSSL's PEM reader doesn't skip a byte-order mark.
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(pem.TrimStart('\uFEFF'));
        int added = 0;

        fixed (byte* p = bytes)
        {
            nint bio = BoringSsl.BIO_new_mem_buf(p, bytes.Length);
            if (bio == 0)
            {
                throw new IOException($"BIO_new_mem_buf: {BoringSsl.LastError()}");
            }

            try
            {
                while (true)
                {
                    nint cert = BoringSsl.PEM_read_bio_X509_AUX(bio, 0, 0, 0);
                    if (cert == 0)
                    {
                        // The end, or a malformed block: that one is refused rather than dropping the rest of the bundle.
                        if (!BoringSsl.ErrorIsEndOfPem())
                        {
                            throw new IOException(
                                $"{source} is malformed after {added} usable certificate(s); "
                                + "the rest of the bundle would have been ignored.");
                        }

                        break;
                    }

                    int ok = BoringSsl.X509_STORE_add_cert(store, cert);

                    if (ok == 1 && !Hinted(ctx, cert) && BoringSsl.SSL_CTX_add_client_CA(ctx, cert) != 1)
                    {
                        BoringSsl.ERR_clear_error();
                    }

                    BoringSsl.X509_free(cert);   // the store and the CA list took their own references

                    if (ok != 1)
                    {
                        throw new IOException($"X509_STORE_add_cert: {BoringSsl.LastError()}");
                    }
                    added++;
                }
            }
            finally
            {
                BoringSsl.BIO_free(bio);
            }
        }

        BoringSsl.ERR_clear_error();   // the end of the bundle leaves a "no start line" error

        if (added == 0)
        {
            throw new IOException($"{source} contained no certificates.");
        }
    }

    // Whether the CertificateRequest hint already names this certificate's subject.
    private static bool Hinted(nint ctx, nint cert)
    {
        nint names = BoringSsl.SSL_CTX_get_client_CA_list(ctx);
        nint subject = BoringSsl.X509_get_subject_name(cert);

        nint name;
        for (nuint i = 0; (name = BoringSsl.OPENSSL_sk_value(names, i)) != 0; i++)
        {
            if (BoringSsl.X509_NAME_cmp(name, subject) == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static void LoadCertificate(nint ctx, TlsCertificate certificate, string what)
    {
        if (certificate.CertificatePath is { } certificatePath)
        {
            // BoringSSL's PEM reader doesn't skip a BOM: such a file goes through the in-memory route without it.
            if (ReadAfterBom(certificatePath) is { } text)
            {
                LoadCertificatePem(ctx, text, $"certificate{what} '{certificatePath}'");
            }
            else if (BoringSsl.SSL_CTX_use_certificate_chain_file(ctx, certificatePath) != 1)
            {
                throw new IOException($"certificate{what} '{certificatePath}': {BoringSsl.LastError()}");
            }
        }
        else
        {
            LoadCertificatePem(ctx, System.Text.Encoding.ASCII.GetBytes(certificate.CertificatePem!), "CertificatePem");
        }

        if (certificate.KeyPath is { } keyPath)
        {
            if (ReadAfterBom(keyPath) is { } text)
            {
                try
                {
                    LoadKeyPem(ctx, text, $"private key{what} '{keyPath}'", what);
                }
                finally
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(text);
                }
            }
            else if (BoringSsl.SSL_CTX_use_PrivateKey_file(ctx, keyPath, BoringSsl.SSL_FILETYPE_PEM) != 1)
            {
                throw BoringSsl.ErrorIsKeyMismatch()
                    ? PairMismatch(what)
                    : new IOException($"private key{what} '{keyPath}': {BoringSsl.LastError()}");
            }
        }
        else
        {
            LoadKeyPem(ctx, System.Text.Encoding.ASCII.GetBytes(certificate.KeyPem!), "KeyPem", what);
        }

        // Checked explicitly: whether the key load notices a mismatch depends on the key types.
        if (BoringSsl.SSL_CTX_check_private_key(ctx) != 1)
        {
            throw PairMismatch(what);
        }
    }

    private static IOException PairMismatch(string what)
    {
        BoringSsl.ERR_clear_error();
        return new IOException(
            $"the certificate and private key{what} do not go together - the key is not the one the "
            + "certificate was issued for.");
    }

    // The file's bytes after a leading UTF-8 BOM, or null when it has none or can't be read: BoringSSL's loader then
    // reports it as it reports any other.
    private static byte[]? ReadAfterBom(string path)
    {
        try
        {
            using FileStream file = File.OpenRead(path);
            Span<byte> head = stackalloc byte[3];
            if (file.ReadAtLeast(head, 3, throwOnEndOfStream: false) < 3 || !head.SequenceEqual(Utf8Bom))
            {
                return null;
            }
            byte[] rest = new byte[file.Length - 3];
            file.ReadExactly(rest);
            return rest;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private static unsafe void LoadCertificatePem(nint ctx, byte[] bytes, string source)
    {
        fixed (byte* p = bytes)
        {
            nint bio = BoringSsl.BIO_new_mem_buf(p, bytes.Length);
            if (bio == 0)
            {
                throw new IOException($"{source}: {BoringSsl.LastError()}");
            }

            try
            {
                nint leaf = BoringSsl.PEM_read_bio_X509(bio, 0, 0, 0);
                if (leaf == 0)
                {
                    throw new IOException($"{source} carries no certificate: {BoringSsl.LastError()}");
                }
                int ok = BoringSsl.SSL_CTX_use_certificate(ctx, leaf);
                BoringSsl.X509_free(leaf);
                if (ok != 1)
                {
                    throw new IOException($"{source}: {BoringSsl.LastError()}");
                }

                // The rest is the chain, closest to the leaf first.
                while (true)
                {
                    nint extra = BoringSsl.PEM_read_bio_X509(bio, 0, 0, 0);
                    if (extra == 0)
                    {
                        // The end, or a malformed block, as a half-written renewal leaves: refused, as the chain file
                        // loader refuses it, rather than serving the leaf with the chain cut.
                        if (!BoringSsl.ErrorIsEndOfPem())
                        {
                            throw new IOException(
                                $"{source} is malformed after the leaf; the rest of the chain "
                                + "would have been ignored and the certificate served without it.");
                        }

                        BoringSsl.ERR_clear_error();
                        break;
                    }
                    if (BoringSsl.SSL_CTX_add_extra_chain_cert(ctx, extra) != 1)
                    {
                        BoringSsl.X509_free(extra);
                        throw new IOException($"{source} chain: {BoringSsl.LastError()}");
                    }
                }
            }
            finally
            {
                BoringSsl.BIO_free(bio);
            }
        }
    }

    private static unsafe void LoadKeyPem(nint ctx, byte[] bytes, string source, string what)
    {
        fixed (byte* p = bytes)
        {
            nint bio = BoringSsl.BIO_new_mem_buf(p, bytes.Length);
            if (bio == 0)
            {
                throw new IOException($"{source}: {BoringSsl.LastError()}");
            }

            try
            {
                nint key = BoringSsl.PEM_read_bio_PrivateKey(bio, 0, 0, 0);
                if (key == 0)
                {
                    throw new IOException($"{source} carries no private key: {BoringSsl.LastError()}");
                }
                int ok = BoringSsl.SSL_CTX_use_PrivateKey(ctx, key);
                BoringSsl.EVP_PKEY_free(key);
                if (ok != 1 && BoringSsl.ErrorIsKeyMismatch())
                {
                    throw PairMismatch(what);
                }
                if (ok != 1)
                {
                    throw new IOException($"{source}: {BoringSsl.LastError()}");
                }
            }
            finally
            {
                BoringSsl.BIO_free(bio);
            }
        }
    }
}
