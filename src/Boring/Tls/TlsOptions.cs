namespace Boring.Tls;

/// <summary>How a <see cref="TlsService"/> terminates TLS, for every connection of a server.</summary>
public sealed class TlsOptions
{
    /// <summary>PEM certificate chain file, leaf first. Set exactly one of this and <see cref="CertificatePem"/>.</summary>
    public string? CertificatePath { get; init; }

    /// <summary>PEM private key file. Set exactly one of this and <see cref="KeyPem"/>.</summary>
    public string? KeyPath { get; init; }

    /// <summary>The certificate chain as PEM text, leaf first.</summary>
    public string? CertificatePem { get; init; }

    /// <summary>The private key as PEM text.</summary>
    public string? KeyPem { get; init; }

    /// <summary>
    /// Further certificates, chosen by the name the client asks for (SNI). The certificate above stays the default, for a
    /// client that sends no name or one not listed. Names are ASCII hostnames, matched exactly and case-insensitively: no
    /// wildcards, IP addresses or non-ASCII names (use the xn-- form).
    /// </summary>
    public IReadOnlyDictionary<string, TlsCertificate>? CertificatesByHost { get; init; }

    /// <summary>
    /// ALPN protocols, most preferred first: the first one the client also offers is chosen. A client offering none of
    /// them continues without ALPN.
    /// </summary>
    public string[] Alpn { get; init; } = ["http/1.1"];

    /// <summary>Milliseconds a connection may take to finish its handshake; 0 is off. Checked four times a second.</summary>
    public int HandshakeTimeoutMs { get; init; } = 10_000;

    /// <summary>The lowest TLS version negotiated. <see cref="TlsProtocolVersion.Default"/> is BoringSSL's own floor, TLS 1.2.</summary>
    public TlsProtocolVersion MinProtocolVersion { get; init; } = TlsProtocolVersion.Default;

    /// <summary>TLS 1.3 suites in preference order, in BoringSSL's names (<c>"TLS_AES_128_GCM_SHA256:..."</c>). Null: BoringSSL's.</summary>
    public string? CipherSuites { get; init; }

    /// <summary>TLS 1.2 ciphers, in BoringSSL's cipher-list syntax. Null: BoringSSL's. No effect on TLS 1.3.</summary>
    public string? CipherList { get; init; }

    /// <summary>
    /// PEM file of the anchors client certificates are validated against (mutual TLS). Set, every client is asked for a
    /// certificate and one whose chain doesn't validate is refused. Revocation isn't checked. The file is read again on
    /// every <see cref="TlsService.ReplaceCertificates"/>.
    /// </summary>
    public string? ClientCaPath { get; init; }

    /// <summary>The client anchors as PEM text: the alternative to <see cref="ClientCaPath"/>. Set at most one of the two.</summary>
    public string? ClientCaPem { get; init; }

    /// <summary>With client anchors set: refuse a client that presents no certificate, rather than leave it to the application.</summary>
    public bool RequireClientCertificate { get; init; }

    /// <summary>
    /// The kernel decrypts inbound records too. Requires <see cref="KernelTx"/>. Experimental: a client's KeyUpdate ends
    /// the connection, and a record that fails to decrypt ends it as a FIN does, with no alert.
    /// </summary>
    public bool KernelRx { get; init; }

    /// <summary>
    /// The kernel encrypts outbound records: for sendfile and TLS offload, at a CPU cost elsewhere. Needs the kernel's
    /// tls module, and pins TLS 1.3, TLS_AES_128_GCM_SHA256 and no session tickets. It is granted per connection
    /// (<see cref="TlsSession.KernelTx"/>): where it isn't, writing plaintext to the connection directly puts it on the wire
    /// unencrypted. An end made while the socket is full can lose the last record and the close_notify.
    /// </summary>
    public bool KernelTx { get; init; }
}
