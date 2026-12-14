using System.Net;
using Boring.Tls;
using Glyph11.Parser;

namespace Boring.Http;

/// <summary>Where an <see cref="HttpApp"/> listens, and the limits it holds requests to.</summary>
public sealed class HttpOptions
{
    /// <summary>The plain HTTP/1.1 port. 0 takes a free one; <see cref="HttpApp.Ports"/> then has it.</summary>
    public ushort Port { get; init; } = 8080;

    /// <summary>The address to listen on. Unset: every address, IPv4 only unless <see cref="DualStack"/>.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>With <see cref="Address"/> unset: one IPv6 socket that also accepts IPv4.</summary>
    public bool DualStack { get; init; }

    /// <summary>A second port, served over TLS with <see cref="Tls"/>. Both or neither.</summary>
    public ushort? TlsPort { get; init; }

    /// <summary>The TLS the <see cref="TlsPort"/> is served with: Boring's BoringSSL, ALPN http/1.1 by default.</summary>
    public TlsOptions? Tls { get; init; }

    /// <summary>Boring's reactor threads, which only wait and accept: requests run on the thread pool. One per 16 cores by default.</summary>
    public int ReactorCount { get; init; } = Math.Max(1, Environment.ProcessorCount / 16);

    /// <summary>How long a connection may stay silent, idle between requests or partway through one, before it is closed; 0 is off.</summary>
    public int ReadTimeoutMs { get; init; } = 60_000;

    /// <summary>How long an answer may wait on a peer that stopped reading before the connection is closed; 0 is off.</summary>
    public int SendTimeoutMs { get; init; } = 60_000;

    /// <summary>The largest request body accepted, after chunked decoding; a larger one is answered 413 and the connection closed.</summary>
    public long MaxRequestBodySize { get; init; } = 8 * 1024 * 1024;

    /// <summary>Glyph11's limits on the request line and headers. A header block larger than <see cref="ParserLimits.MaxTotalHeaderBytes"/> is answered 431.</summary>
    public ParserLimits Limits { get; init; } = ParserLimits.Default with { MaxTotalHeaderBytes = 64 * 1024 };

    /// <summary>The write buffer each connection starts with. It grows to fit a larger answer, and an idle connection keeps it.</summary>
    public int WriteBufferSize { get; init; } = 4 * 1024;

    /// <summary>Gets what a handler throws, and the server's own faults. Unset: standard error.</summary>
    public Action<Exception>? OnError { get; init; }
}
