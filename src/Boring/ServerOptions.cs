using System.Net;

namespace Boring;

/// <summary>How a <see cref="Server"/> listens, and what each connection gets.</summary>
public sealed class ServerOptions
{
    /// <summary>The port to listen on. 0 takes a free one, which <see cref="Server.EndPoint"/> then has.</summary>
    public ushort Port { get; init; } = 8080;

    /// <summary>More ports for the same handler. <see cref="TcpConnection.ListenerPort"/> says which one a connection came in on.</summary>
    public ushort[] ExtraPorts { get; init; } = [];

    /// <summary>The address to listen on. Unset: every address, IPv4 only unless <see cref="DualStack"/>.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>With <see cref="Address"/> unset, one IPv6 socket that also accepts IPv4.</summary>
    public bool DualStack { get; init; }

    /// <summary>Accept queue depth of each listener.</summary>
    public int ListenBacklog { get; init; } = 1024;

    /// <summary>
    /// Reactor threads, each with its own epoll set and SO_REUSEPORT listener per port. They only wait, accept and hand
    /// what is ready to the thread pool, where handlers run. One per 16 cores by default.
    /// </summary>
    public int ReactorCount { get; init; } = Math.Max(1, Environment.ProcessorCount / 16);

    /// <summary>Events one epoll_wait takes at most.</summary>
    public int MaxEventsPerWait { get; init; } = 512;

    /// <summary>Bytes per pooled receive buffer: what one recv reads at most.</summary>
    public int RecvBufferSize { get; init; } = 16 * 1024;

    /// <summary>
    /// The size of the segments a connection's writes fill, rented from a pool as writes need them. A flush sends them in
    /// one sendmsg and gives them back, so a connection between flushes holds none.
    /// </summary>
    public int WriteBufferSize { get; init; } = 16 * 1024;

    /// <summary>TCP_NODELAY on every accepted connection.</summary>
    public bool NoDelay { get; init; } = true;

    /// <summary>
    /// Milliseconds a read may wait on a silent peer, and a peer has to close once its handler has returned; 0 is off.
    /// Checked four times a second.
    /// </summary>
    public int ReadTimeoutMs { get; init; } = 60_000;

    /// <summary>Milliseconds a flush may wait on a peer that stopped reading; 0 is off. Checked four times a second.</summary>
    public int SendTimeoutMs { get; init; } = 60_000;

    /// <summary>Gets what a handler throws, and a reactor's fault. Unset: standard error.</summary>
    public Action<Exception>? OnError { get; init; }
}
