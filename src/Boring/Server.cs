using System.Net;
using System.Net.Sockets;
using BufferPool;

namespace Boring;

/// <summary>
/// A TCP server on epoll. A few reactor threads wait for readiness and accept; every connection's handler runs on the .NET
/// thread pool, so one that blocks or computes holds only its own thread.
/// </summary>
public sealed unsafe class Server : IDisposable
{
    internal readonly Func<TcpConnection, Task> Handler;
    internal readonly NativeBufferPool Buffers;
    internal readonly NativeBufferPool WriteBuffers;
    private Reactor[] _reactors = [];
    private int _live;
    private int _state;   // 0 created, 1 running, 2 stopped

    /// <param name="options">How it listens, and what each connection gets.</param>
    /// <param name="handler">Serves one connection, on the thread pool; the connection ends when its task does.</param>
    public Server(ServerOptions options, Func<TcpConnection, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ReactorCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RecvBufferSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.WriteBufferSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxEventsPerWait, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.ReadTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegative(options.SendTimeoutMs);
        Options = options;
        Handler = handler;
        Buffers = new NativeBufferPool(new NativeBufferPoolOptions { BufferSize = options.RecvBufferSize });
        WriteBuffers = new NativeBufferPool(new NativeBufferPoolOptions { BufferSize = options.WriteBufferSize });
    }

    public ServerOptions Options { get; }

    /// <summary>The address listened on, with the port the kernel picked for a <see cref="ServerOptions.Port"/> of 0. Set by <see cref="Start"/>.</summary>
    public IPEndPoint? EndPoint { get; private set; }

    /// <summary>The ports listened on, <see cref="ServerOptions.Port"/> first, as bound. Set by <see cref="Start"/>.</summary>
    public IReadOnlyList<ushort> Ports { get; private set; } = [];

    /// <summary>Connections accepted and not released yet.</summary>
    public int ConnectionCount => Volatile.Read(ref _live);

    internal IReadOnlyList<Reactor> Reactors => _reactors;

    /// <summary>Opens one listener per reactor on each port, then starts the reactors.</summary>
    public void Start()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new InvalidOperationException("A server starts once.");
        }

        IPAddress address = Options.Address ?? (Options.DualStack ? IPAddress.IPv6Any : IPAddress.Any);
        ushort[] wanted = [Options.Port, .. Options.ExtraPorts];

        var listeners = new List<(int Fd, ushort Port)>[Options.ReactorCount];
        var reactors = new List<Reactor>();
        var bound = new ushort[wanted.Length];
        try
        {
            for (int r = 0; r < listeners.Length; r++)
            {
                listeners[r] = [];
            }

            for (int p = 0; p < wanted.Length; p++)
            {
                // The first listener of a port asked as 0 gets a free one; the other reactors' join it.
                for (int r = 0; r < listeners.Length; r++)
                {
                    ushort port = r == 0 ? wanted[p] : bound[p];
                    int fd = OpenListener(new IPEndPoint(address, port), out ushort got);
                    listeners[r].Add((fd, got));
                    bound[p] = got;
                }
            }

            for (int r = 0; r < listeners.Length; r++)
            {
                reactors.Add(new Reactor(this, r, [.. listeners[r]]));
            }
        }
        catch
        {
            foreach (Reactor reactor in reactors)
            {
                reactor.CloseAll();
            }
            for (int r = reactors.Count; r < listeners.Length; r++)
            {
                foreach ((int fd, _) in listeners[r] ?? [])
                {
                    Native.close(fd);
                }
            }
            Volatile.Write(ref _state, 2);
            throw;
        }

        Ports = bound;
        EndPoint = new IPEndPoint(address, bound[0]);
        _reactors = [.. reactors];
        foreach (Reactor reactor in _reactors)
        {
            reactor.Start();
        }
    }

    /// <summary>Stops accepting, ends every connection, and waits up to 5 seconds for their handlers to return.</summary>
    public void Stop() => Stop(TimeSpan.FromSeconds(5));

    /// <summary>Stops accepting, ends every connection, and waits up to <paramref name="drain"/> for their handlers to return.</summary>
    public void Stop(TimeSpan drain)
    {
        if (Interlocked.Exchange(ref _state, 2) != 1)
        {
            return;
        }

        foreach (Reactor reactor in _reactors)
        {
            reactor.RequestStop();
        }
        foreach (Reactor reactor in _reactors)
        {
            reactor.Join();
            reactor.CloseAll();
        }

        long deadline = Environment.TickCount64 + (long)drain.TotalMilliseconds;
        while (Volatile.Read(ref _live) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(1);
        }

        // A handler still running past the drain may still hold received or written buffers: those stay allocated.
        if (Volatile.Read(ref _live) == 0)
        {
            Buffers.Dispose();
            WriteBuffers.Dispose();
        }
    }

    public void Dispose() => Stop();

    internal void ConnectionStarted() => Interlocked.Increment(ref _live);

    internal void ConnectionEnded() => Interlocked.Decrement(ref _live);

    internal void ReportError(Exception error)
    {
        if (Options.OnError is { } onError)
        {
            try
            {
                onError(error);
            }
            catch
            {
                // A failing error sink has nowhere left to report to.
            }
            return;
        }

        Console.Error.WriteLine($"[boring] {error}");
    }

    private int OpenListener(IPEndPoint endPoint, out ushort port)
    {
        bool v6 = endPoint.AddressFamily == AddressFamily.InterNetworkV6;
        int fd = Native.socket(v6 ? Native.AF_INET6 : Native.AF_INET, Native.SOCK_STREAM | Native.SOCK_NONBLOCK | Native.SOCK_CLOEXEC, 0);
        if (fd < 0)
        {
            throw Native.Failure("socket", Native.Errno);
        }

        try
        {
            Native.SetInt(fd, Native.SOL_SOCKET, Native.SO_REUSEADDR, 1);
            if (Native.SetInt(fd, Native.SOL_SOCKET, Native.SO_REUSEPORT, 1) < 0)
            {
                throw Native.Failure("setsockopt(SO_REUSEPORT)", Native.Errno);
            }
            if (v6 && endPoint.Address.Equals(IPAddress.IPv6Any))
            {
                Native.SetInt(fd, Native.IPPROTO_IPV6, Native.IPV6_V6ONLY, Options.DualStack ? 0 : 1);
            }

            byte* address = stackalloc byte[28];
            uint length = Native.WriteSockAddr(endPoint, address);
            if (Native.bind(fd, address, length) < 0)
            {
                throw Native.Failure($"bind({endPoint})", Native.Errno);
            }
            if (Native.listen(fd, Options.ListenBacklog) < 0)
            {
                throw Native.Failure("listen", Native.Errno);
            }

            length = 28;
            if (Native.getsockname(fd, address, &length) < 0)
            {
                throw Native.Failure("getsockname", Native.Errno);
            }

            port = (ushort)Native.ReadPort(address);
            return fd;
        }
        catch
        {
            Native.close(fd);
            throw;
        }
    }
}
