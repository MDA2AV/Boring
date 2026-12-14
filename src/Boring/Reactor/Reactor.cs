using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static Boring.Native;

namespace Boring;

/// <summary>
/// One epoll set with its listeners and the connections they accepted. It waits, accepts, sweeps the timeouts, and hands
/// what became ready to the thread pool. It never runs a handler, so nothing a handler does can keep it from the next event.
/// </summary>
internal sealed unsafe partial class Reactor
{
    // epoll data: (generation << 32) | slot for a connection. Slots stay below 2^31, so a low half from there up is one of
    // these: a listener, by its index, or the wake.
    private const uint ListenerBase = 0x8000_0000, WakeLow = 0xFFFF_FFFF;
    private const ulong WakeToken = 0xFFFF_FFFF_FFFF_FFFF;

    private const int TickMs = 250;

    private readonly Server _server;
    private readonly ServerConfig _config;
    internal readonly int Id;
    private readonly int[] _listenFds;
    private readonly ushort[] _listenPorts;
    private int _epfd;
    private int _wakeFd;
    private Thread? _thread;
    private volatile bool _stopping;
    private bool _acceptPaused;

    // Connections by slot, touched only on this reactor's thread, and by Stop once that thread has ended. A connection that
    // ends hands its slot back through _freeSlots; its next tenant gets a new generation, so an event still on its way for
    // the old one is dropped.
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
        _config = server.Config;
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
    /// After the thread has ended, or when it never started: closes the listeners and the epoll set, and with
    /// <paramref name="stopping"/> ends every connection, on the thread pool, where its handler sees the end.
    /// </summary>
    public void CloseAll(bool stopping)
    {
        CloseListeners();

        if (stopping)
        {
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

    private void Run()
    {
        int maxEvents = _config.MaxEventsPerWait;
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
