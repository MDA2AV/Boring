using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static Boring.Native;

namespace Boring;

/// <summary>
/// One epoll set with its listeners and the connections they accepted. Its thread waits, accepts, checks the timeouts and
/// hands what became ready to the thread pool; it never runs a handler.
/// </summary>
internal sealed unsafe class Reactor
{
    // epoll data: (generation << 32) | slot for a connection. Slots stay below 2^31, so a low half from there up is a
    // listener, by its index, or the wake.
    private const uint ListenerBase = 0x8000_0000, WakeLow = 0xFFFF_FFFF;
    private const ulong WakeToken = 0xFFFF_FFFF_FFFF_FFFF;

    private const int TickMs = 250;

    private readonly Server _server;
    private readonly ServerOptions _options;
    private readonly WorkQueue _work = new();
    internal readonly int Id;
    private readonly int[] _listenFds;
    private readonly ushort[] _listenPorts;
    private int _epfd;
    private int _wakeFd;
    private Thread? _thread;
    private volatile bool _stopping;
    private bool _acceptPaused;

    // Connections by slot, touched only on this thread, and by CloseAll once it has ended. A slot's next tenant gets a new
    // generation, so an event still on its way for the old one is dropped.
    private TcpConnection?[] _connections = new TcpConnection?[256];
    private int _slotsUsed;
    private uint _generation;
    private readonly ConcurrentQueue<int> _freeSlots = new();

    /// <summary>Connections this reactor accepted.</summary>
    internal int Accepted;

    /// <summary>Slots ever handed out: what the table grew to.</summary>
    internal int SlotsUsed => _slotsUsed;

    public Reactor(Server server, int id, (int Fd, ushort Port)[] listeners)
    {
        _server = server;
        _options = server.Options;
        Id = id;

        _epfd = epoll_create1(EPOLL_CLOEXEC);
        if (_epfd < 0)
        {
            throw Failure("epoll_create1", Errno);
        }

        _wakeFd = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
        bool ok = _wakeFd >= 0 && EpollAdd(_epfd, _wakeFd, EPOLLIN, WakeToken) == 0;
        for (int i = 0; ok && i < listeners.Length; i++)
        {
            ok = EpollAdd(_epfd, listeners[i].Fd, EPOLLIN | EPOLLET, 0xFFFF_FFFF_0000_0000 | (ListenerBase + (uint)i)) == 0;
        }

        if (!ok)
        {
            int errno = Errno;
            if (_wakeFd >= 0)
            {
                close(_wakeFd);
            }
            close(_epfd);
            throw Failure("reactor setup", errno);
        }

        _listenFds = [.. listeners.Select(l => l.Fd)];
        _listenPorts = [.. listeners.Select(l => l.Port)];
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = $"boring-reactor-{Id}" };
        _thread.Start();
    }

    public void RequestStop()
    {
        _stopping = true;
        ulong one = 1;
        write(_wakeFd, (byte*)&one, sizeof(ulong));
    }

    public void Join() => _thread?.Join();

    /// <summary>
    /// Once the thread has ended, or never started: closes the listeners and the epoll set, and ends every connection on
    /// the thread pool, where its handler sees the end.
    /// </summary>
    public void CloseAll()
    {
        CloseListeners();

        for (int slot = 0; slot < _slotsUsed; slot++)
        {
            TcpConnection? connection = _connections[slot];
            if (connection is not null && connection.TryAddRef())
            {
                ThreadPool.UnsafeQueueUserWorkItem(static c =>
                {
                    c.StopNow();
                    c.Release();
                }, connection, preferLocal: false);
            }
        }

        int fd = Interlocked.Exchange(ref _epfd, -1);
        if (fd >= 0)
        {
            close(fd);
        }
        fd = Interlocked.Exchange(ref _wakeFd, -1);
        if (fd >= 0)
        {
            close(fd);
        }
    }

    internal void FreeSlot(int slot) => _freeSlots.Enqueue(slot);

    /// <summary>This reactor's thread: runs <paramref name="item"/> on the pool, with the rest of this batch of events.</summary>
    internal void Queue(IThreadPoolWorkItem item) => _work.Enqueue(item);

    private void Run()
    {
        int maxEvents = _options.MaxEventsPerWait;
        byte* events = (byte*)NativeMemory.Alloc((nuint)(maxEvents * EpollEventSize));
        try
        {
            Loop(events, maxEvents);
        }
        catch (Exception e)
        {
            _server.ReportError(new InvalidOperationException($"Boring reactor {Id} stopped: {e.Message}", e));
            CloseListeners();   // the kernel then gives new connections to the other reactors' listeners
        }
        finally
        {
            NativeMemory.Free(events);
        }
    }

    private void Loop(byte* events, int maxEvents)
    {
        bool sweeps = _options.ReadTimeoutMs > 0 || _options.SendTimeoutMs > 0;
        long nextTick = MonotonicMs + TickMs;

        while (!_stopping)
        {
            int timeout = sweeps ? (int)Math.Clamp(nextTick - MonotonicMs, 0, TickMs) : -1;
            if (_acceptPaused)
            {
                timeout = timeout < 0 ? 100 : Math.Min(timeout, 100);
            }

            int n = epoll_wait(_epfd, events, maxEvents, timeout);
            if (n < 0)
            {
                int errno = Errno;
                if (errno == EINTR)
                {
                    continue;
                }
                throw Failure("epoll_wait", errno);
            }

            if (_acceptPaused)
            {
                AcceptAll();
            }

            for (int i = 0; i < n; i++)
            {
                Dispatch(EventData(events, i), EventMask(events, i));
            }
            _work.Dispatch();

            if (sweeps && MonotonicMs >= nextTick)
            {
                Sweep();
                nextTick = MonotonicMs + TickMs;
            }
        }
    }

    private void Dispatch(ulong data, uint mask)
    {
        uint low = (uint)data;
        if (low >= ListenerBase)
        {
            if (low == WakeLow)
            {
                ulong value;
                read(_wakeFd, (byte*)&value, sizeof(ulong));
            }
            else
            {
                Accept((int)(low - ListenerBase));
            }
            return;
        }

        int slot = (int)low;
        TcpConnection? connection = slot < _slotsUsed ? _connections[slot] : null;
        if (connection is null || connection.Generation != (uint)(data >> 32))
        {
            return;   // for an earlier tenant of the slot
        }

        if ((mask & (EPOLLRDHUP | EPOLLHUP | EPOLLERR)) != 0)
        {
            connection.MarkHangUp();
        }
        if ((mask & (EPOLLIN | EPOLLRDHUP | EPOLLHUP | EPOLLERR)) != 0)
        {
            connection.OnReadable();
        }
        if ((mask & (EPOLLOUT | EPOLLHUP | EPOLLERR)) != 0)
        {
            connection.OnWritable();
        }
    }

    private void AcceptAll()
    {
        _acceptPaused = false;
        for (int i = 0; i < _listenFds.Length && !_acceptPaused; i++)
        {
            Accept(i);
        }
    }

    // Edge-triggered: takes the whole queue, or pauses for a retry every 100 ms when the process is out of descriptors or
    // memory, since the edge that said connections wait is spent.
    private void Accept(int index)
    {
        while (!_stopping)
        {
            int listenFd = _listenFds[index];
            if (listenFd < 0)
            {
                return;
            }

            int fd = accept4(listenFd, null, null, SOCK_NONBLOCK | SOCK_CLOEXEC);
            if (fd >= 0)
            {
                Adopt(fd, _listenPorts[index]);
                continue;
            }

            int errno = Errno;
            if (errno == EAGAIN)
            {
                return;
            }
            if (errno is EMFILE or ENFILE or ENOBUFS or ENOMEM)
            {
                _acceptPaused = true;
                return;
            }

            // Linux hands a queued connection's own network error to accept, which consumes it, and EPERM is a firewall
            // refusing one: the rest of the queue is still there.
            if (errno is EINTR or ECONNABORTED or EPERM or EPROTO or ENOPROTOOPT or EOPNOTSUPP or ENETDOWN or ENETUNREACH
                or EHOSTDOWN or EHOSTUNREACH or ENONET)
            {
                continue;
            }

            _server.ReportError(Failure("accept4", errno));
            return;
        }
    }

    private void Adopt(int fd, ushort port)
    {
        if (_options.NoDelay)
        {
            SetInt(fd, IPPROTO_TCP, TCP_NODELAY, 1);
        }

        int slot = TakeSlot();
        uint generation = ++_generation;
        var connection = new TcpConnection(_server, this, fd, port, slot, generation);
        _connections[slot] = connection;

        if (EpollAdd(_epfd, fd, EPOLLIN | EPOLLOUT | EPOLLRDHUP | EPOLLET, ((ulong)generation << 32) | (uint)slot) < 0)
        {
            _server.ReportError(Failure("epoll_ctl", Errno));
            _connections[slot] = null;
            _freeSlots.Enqueue(slot);
            close(fd);
            return;
        }

        Accepted++;
        _server.ConnectionStarted();
        Queue(connection.Start);
    }

    private int TakeSlot()
    {
        if (_freeSlots.TryDequeue(out int slot))
        {
            return slot;
        }
        if (_slotsUsed == _connections.Length)
        {
            Array.Resize(ref _connections, _connections.Length * 2);
        }
        return _slotsUsed++;
    }

    // On the tick: a read or flush past its time ends, and a peer that hasn't closed in its time once the handler is gone
    // is let go. Ending one is a shutdown of its socket, which wakes what waits on it through the ordinary events.
    private void Sweep()
    {
        long now = MonotonicMs;
        int readMs = _options.ReadTimeoutMs;
        int sendMs = _options.SendTimeoutMs;

        for (int slot = 0; slot < _slotsUsed; slot++)
        {
            _connections[slot]?.Sweep(now, readMs, sendMs);
        }
    }

    private void CloseListeners()
    {
        for (int i = 0; i < _listenFds.Length; i++)
        {
            int fd = Interlocked.Exchange(ref _listenFds[i], -1);
            if (fd >= 0)
            {
                close(fd);
            }
        }
    }
}
