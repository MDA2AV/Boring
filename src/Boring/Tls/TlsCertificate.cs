namespace Boring.Tls;

/// <summary>A certificate and its key, each from exactly one source: an entry of <see cref="TlsOptions.CertificatesByHost"/>.</summary>
public sealed class TlsCertificate
{
    /// <summary>PEM certificate chain file, leaf first.</summary>
    public string? CertificatePath { get; init; }

    /// <summary>PEM private key file.</summary>
    public string? KeyPath { get; init; }

    /// <summary>The certificate chain as PEM text, leaf first.</summary>
    public string? CertificatePem { get; init; }

    /// <summary>The private key as PEM text.</summary>
    public string? KeyPem { get; init; }
}
