using System.Net;

namespace Boring;

/// <summary>The TCP listeners and what every accepted connection gets.</summary>
public sealed class TcpOptions
{
    /// <summary>The port to listen on. 0 takes a free one; <see cref="Server.EndPoint"/> then has it.</summary>
    public ushort Port { get; init; } = 8080;

    /// <summary>More ports, served by the same handler. <see cref="TcpConnection.ListenerPort"/> says which one a connection came in on.</summary>
    public ushort[] ExtraPorts { get; init; } = [];

    /// <summary>The address to listen on. Unset: every address, IPv4 only unless <see cref="ServerConfig.DualStack"/>.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>Accept queue depth of each listener.</summary>
    public int ListenBacklog { get; init; } = 1024;

    /// <summary>
    /// A connection's write buffer, made on its first write. It grows to hold whatever is written before a flush, and once
    /// a flush has sent everything, a buffer grown past this size is let go, so the most an idle connection keeps is this.
    /// </summary>
    public int WriteSlabSize { get; init; } = 16 * 1024;

    /// <summary>TCP_NODELAY on every accepted connection.</summary>
    public bool NoDelay { get; init; } = true;

    /// <summary>
    /// How long a read may wait on a silent peer before the connection is closed, in milliseconds; 0 is off. It covers an
    /// idle keep-alive connection, and the time a peer has to close once its handler has returned and the FIN went out.
    /// Checked four times a second.
    /// </summary>
    public int ReadTimeoutMs { get; init; } = 60_000;

    /// <summary>
    /// How long a flush may wait for a peer that stopped reading before the connection is closed, in milliseconds; 0 is off.
    /// Checked four times a second.
    /// </summary>
    public int SendTimeoutMs { get; init; } = 60_000;
}
