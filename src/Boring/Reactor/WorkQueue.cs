using System.Collections.Concurrent;

namespace Boring;

/// <summary>
/// How a reactor's ready work reaches the thread pool, as System.Net.Sockets' engine does it: queued here, and run by
/// processors, pool work items that take one item after another. A batch of events costs one dispatch, and a processor
/// that leaves work queued behind the item it runs asks for another, so a handler that blocks holds only its own thread.
/// </summary>
internal sealed class WorkQueue : IThreadPoolWorkItem
{
    private const int NotScheduled = 0, Determining = 1, Scheduled = 2;

    private readonly ConcurrentQueue<IThreadPoolWorkItem> _items = new();
    private int _stage;
    private bool _queued;   // the reactor's thread: this batch of events queued something

    /// <summary>The reactor's thread: runs <paramref name="item"/> on the pool, with whatever else this batch queues.</summary>
    public void Enqueue(IThreadPoolWorkItem item)
    {
        _items.Enqueue(item);
        _queued = true;
    }

    /// <summary>The reactor's thread, once a batch of events is dispatched: one processor for all of it.</summary>
    public void Dispatch()
    {
        if (_queued)
        {
            _queued = false;
            Schedule();
        }
    }

    private void Schedule()
    {
        if (Interlocked.Exchange(ref _stage, Scheduled) == NotScheduled)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        IThreadPoolWorkItem? item;
        while (true)
        {
            // Determining before the look: an item queued after it is either found by the look, or its queuing sees
            // Determining, sets Scheduled without starting a processor, and this one looks again.
            Volatile.Write(ref _stage, Determining);
            Interlocked.MemoryBarrier();
            if (_items.TryDequeue(out item))
            {
                break;
            }
            if (Interlocked.CompareExchange(ref _stage, NotScheduled, Determining) == Determining)
            {
                return;
            }
        }

        // From here another processor may start: at once if something was queued meanwhile, or for what waits behind this item.
        if (Interlocked.CompareExchange(ref _stage, NotScheduled, Determining) == Scheduled)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);   // its queuing set Scheduled and left it to us
        }
        else if (!_items.IsEmpty)
        {
            Schedule();
        }

        long start = Environment.TickCount64;
        while (true)
        {
            item.Execute();

            // A processor that has run long, behind a stream of events or slow handlers, gives its thread back to the
            // pool's other work, and what is left goes to another.
            if (Environment.TickCount64 - start >= 15)
            {
                if (!_items.IsEmpty)
                {
                    Schedule();
                }
                return;
            }

            if (!_items.TryDequeue(out item))
            {
                return;
            }
            if (!_items.IsEmpty)
            {
                Schedule();   // more behind this item: another processor takes it while this one runs
            }
        }
    }
}
