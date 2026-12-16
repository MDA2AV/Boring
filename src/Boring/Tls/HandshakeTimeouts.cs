using System.Collections.Concurrent;

namespace Boring.Tls;

/// <summary>
/// Handshakes still running, oldest first, and a timer that cuts those past their deadline. Every entry gets the same
/// timeout, so insertion order is deadline order and a sweep stops at the first entry not yet due.
/// </summary>
internal sealed class HandshakeTimeouts : IDisposable
{
    private readonly ConcurrentQueue<Entry> _entries = new();
    private readonly int _timeoutMs;
    private readonly Timer _timer;
    private int _sweeping;

    public sealed class Entry
    {
        public TcpConnection? Conn;   // null once settled; the entry still waits out its deadline in the queue
        public long DeadlineMs;
    }

    public HandshakeTimeouts(int timeoutMs)
    {
        _timeoutMs = timeoutMs;
        _timer = new Timer(static s => ((HandshakeTimeouts)s!).Sweep(), this, 250, 250);
    }

    public Entry Track(TcpConnection conn)
    {
        var entry = new Entry { Conn = conn, DeadlineMs = Native.MonotonicMs + _timeoutMs };
        _entries.Enqueue(entry);
        return entry;
    }

    public static void Settle(Entry entry) => Volatile.Write(ref entry.Conn, null);

    public void Dispose() => _timer.Dispose();

    // On the timer's thread, which runs no handler: the socket is cut, and the handshake's read wakes on the pool and fails.
    private void Sweep()
    {
        if (Interlocked.Exchange(ref _sweeping, 1) != 0)
        {
            return;   // the last tick's sweep is still running
        }

        try
        {
            long now = Native.MonotonicMs;
            while (_entries.TryPeek(out Entry? head))
            {
                TcpConnection? conn = Volatile.Read(ref head.Conn);
                if (conn is not null && now < head.DeadlineMs)
                {
                    return;
                }

                _entries.TryDequeue(out _);
                conn?.TimeOut();
            }
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }
}
