using static Boring.Native;

namespace Boring;

internal sealed unsafe partial class Reactor
{
    private void Loop(byte* events, int maxEvents)
    {
        TcpOptions tcp = _config.Tcp;
        bool sweeps = tcp.ReadTimeoutMs > 0 || tcp.SendTimeoutMs > 0;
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
            StartProcessing();

            if (sweeps && MonotonicMs >= nextTick)
            {
                TcpSweep();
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
}
