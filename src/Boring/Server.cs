using System.Net;
using System.Net.Sockets;
using Boring.Utils;

namespace Boring;

/// <summary>
/// A TCP server on epoll. A few reactor threads wait for readiness and accept, and never run a handler: handlers run on the
/// .NET thread pool, so one that blocks or computes holds only its own thread while the pool runs the others.
/// </summary>
public sealed unsafe class Server : IDisposable
{
    internal readonly ServerConfig Config;
    internal readonly RecvBufferPool Buffers;
    private Reactor[] _reactors = [];
    private int _live;
    private int _state;   // 0 created, 1 running, 2 stopped

    public Server(ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(config.Tcp);
        ArgumentOutOfRangeException.ThrowIfLessThan(config.ReactorCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(config.RecvBufferSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(config.MaxEventsPerWait, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(config.Tcp.WriteSlabSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(config.Tcp.ReadTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegative(config.Tcp.SendTimeoutMs);
        Config = config;
        Buffers = new RecvBufferPool(config.RecvBufferSize);
    }

    /// <summary>Serves one connection for its whole life, on the thread pool. The connection ends when its task does.</summary>
    public Func<TcpConnection, Task>? TcpHandle { get; set; }

    /// <summary>The address <see cref="TcpOptions.Port"/> is listened on, with the port the kernel picked for 0. Set by <see cref="Start"/>.</summary>
    public IPEndPoint? EndPoint { get; private set; }

    /// <summary>The ports listened on, <see cref="TcpOptions.Port"/> first, as bound. Set by <see cref="Start"/>.</summary>
    public IReadOnlyList<ushort> Ports { get; private set; } = [];

    /// <summary>Connections accepted and not ended yet.</summary>
    public int ConnectionCount => Volatile.Read(ref _live);

    internal IReadOnlyList<Reactor> Reactors => _reactors;

    /// <summary>Opens one listener per reactor on each port, then starts the reactors.</summary>
    public void Start()
    {
        if (TcpHandle is null)
        {
            throw new InvalidOperationException("Set TcpHandle before Start.");
        }
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new InvalidOperationException("A server starts once.");
        }

        TcpOptions tcp = Config.Tcp;
        IPAddress address = tcp.Address ?? (Config.DualStack ? IPAddress.IPv6Any : IPAddress.Any);
        ushort[] wanted = [tcp.Port, .. tcp.ExtraPorts];

        var listeners = new List<(int Fd, ushort Port)>[Config.ReactorCount];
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
                // The first listener of a port asked as 0 gets a free one; every other reactor's joins it.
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
                reactor.CloseAll(stopping: true);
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
            reactor.CloseAll(stopping: true);
        }

        long deadline = Environment.TickCount64 + (long)drain.TotalMilliseconds;
        while (Volatile.Read(ref _live) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(1);
        }

        // A handler still running past the drain may still hold received buffers: those stay allocated.
        if (Volatile.Read(ref _live) == 0)
        {
            Buffers.Dispose();
        }
    }

    public void Dispose() => Stop();

    internal void ConnectionStarted() => Interlocked.Increment(ref _live);

    internal void ConnectionEnded() => Interlocked.Decrement(ref _live);

    internal void ReportError(Exception error)
    {
        if (Config.OnError is { } onError)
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
                Native.SetInt(fd, Native.IPPROTO_IPV6, Native.IPV6_V6ONLY, Config.DualStack ? 0 : 1);
            }

            byte* address = stackalloc byte[28];
            uint length = Native.WriteSockAddr(endPoint, address);
            if (Native.bind(fd, address, length) < 0)
            {
                throw Native.Failure($"bind({endPoint})", Native.Errno);
            }
            if (Native.listen(fd, Config.Tcp.ListenBacklog) < 0)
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
