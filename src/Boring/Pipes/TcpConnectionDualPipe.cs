using System.IO.Pipelines;

namespace Boring;

/// <summary>A duplex pipe over a plain connection: <see cref="TcpConnectionPipeReader"/> and <see cref="TcpConnectionPipeWriter"/>.</summary>
public sealed class TcpConnectionDualPipe : IDuplexPipe
{
    private readonly TcpConnectionPipeReader _input;

    public PipeReader Input => _input;

    public PipeWriter Output { get; }

    /// <summary>The connection this is a pipe over.</summary>
    public TcpConnection Connection { get; }

    public TcpConnectionDualPipe(TcpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Connection = connection;
        _input = new TcpConnectionPipeReader(connection);
        Output = new TcpConnectionPipeWriter(connection);
    }
}
