using static Boring.Native;

namespace Boring;

internal sealed unsafe partial class Reactor
{
    private void AcceptAll()
    {
        _acceptPaused = false;
        for (int i = 0; i < _listenFds.Length && !_acceptPaused; i++)
        {
            Accept(i);
        }
    }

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
            if (errno is EINTR or ECONNABORTED)
            {
                continue;
            }
            if (errno is EMFILE or ENFILE or ENOBUFS or ENOMEM)
            {
                // The edge that said connections wait is spent, so the loop tries again every 100 ms until one goes through.
                _acceptPaused = true;
                return;
            }

            _server.ReportError(Failure("accept4", errno));
            return;
        }
    }

    private void Adopt(int fd, ushort port)
    {
        if (_config.Tcp.NoDelay)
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
}
