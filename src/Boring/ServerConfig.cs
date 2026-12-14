namespace Boring;

/// <summary>The server's shape: how many reactors watch its sockets, its receive buffers, and its TCP listeners.</summary>
public sealed class ServerConfig
{
    /// <summary>
    /// Reactor threads. Each has its own epoll set and its own SO_REUSEPORT listener per port, and only waits, accepts and
    /// hands what is ready to the thread pool, where handlers run. One per 16 cores by default.
    /// </summary>
    public int ReactorCount { get; init; } = Math.Max(1, Environment.ProcessorCount / 16);

    /// <summary>With <see cref="TcpOptions.Address"/> unset: one IPv6 socket that also accepts IPv4, instead of IPv4 only.</summary>
    public bool DualStack { get; init; }

    /// <summary>
    /// Bytes per receive buffer: what one recv reads at most, and the size of each item a read hands out. Pooled across
    /// the server, and held by a connection only while its handler holds what was received.
    /// </summary>
    public int RecvBufferSize { get; init; } = 16 * 1024;

    /// <summary>Events one epoll_wait takes at most.</summary>
    public int MaxEventsPerWait { get; init; } = 512;

    /// <summary>The TCP listeners and connections.</summary>
    public TcpOptions Tcp { get; init; } = new();

    /// <summary>Gets what a handler throws and a reactor's fault. Unset: standard error.</summary>
    public Action<Exception>? OnError { get; init; }
}
