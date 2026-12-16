namespace Boring.Tls;

/// <summary>The lowest TLS version a server negotiates (<see cref="TlsOptions.MinProtocolVersion"/>).</summary>
public enum TlsProtocolVersion
{
    /// <summary>BoringSSL's own floor: TLS 1.2.</summary>
    Default = 0,

    Tls12 = 1,

    /// <summary>TLS 1.3 only.</summary>
    Tls13 = 2,
}
