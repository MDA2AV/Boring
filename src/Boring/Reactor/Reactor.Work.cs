using System.Collections.Concurrent;

namespace Boring;

/// <summary>
/// How what became ready reaches the thread pool, the way System.Net.Sockets' engine does it: the reactor queues it here,
/// and processors, thread-pool work items, run it one item after another. A batch of events costs one dispatch instead of
/// one each. A processor that leaves work queued behind the item it runs asks for another, so a handler that blocks or
/// computes holds only its own thread while the rest of the queue goes on.
/// </summary>
internal sealed partial class Reactor
{
    private const int NotScheduled = 0, Determining = 1, Scheduled = 2;

    private readonly ConcurrentQueue<IThreadPoolWorkItem> _work = new();
    private Processor? _processor;
    private int _stage;
    private bool _queued;   // reactor thread: this batch of events queued something

    /// <summary>Reactor thread: has <paramref name="item"/> run on the pool, with whatever else this batch of events queues.</summary>
    internal void Queue(IThreadPoolWorkItem item)
    {
        _work.Enqueue(item);
        _queued = true;
    }

    // Reactor thread, once a batch of events is dispatched: one processor for all of it.
    private void StartProcessing()
    {
        if (_queued)
        {
            _queued = false;
            ScheduleProcessor();
        }
    }

    private void ScheduleProcessor()
    {
        if (Interlocked.Exchange(ref _stage, Scheduled) == NotScheduled)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_processor ??= new Processor(this), preferLocal: false);
        }
    }

    private void Process()
    {
        IThreadPoolWorkItem? item;
        while (true)
        {
            // Determining before the look: an item queued after it is either found by the look, or its queuing sees
            // Determining, sets Scheduled without starting a processor, and this one looks again.
            Volatile.Write(ref _stage, Determining);
            Interlocked.MemoryBarrier();
            if (_work.TryDequeue(out item))
            {
                break;
            }
            if (Interlocked.CompareExchange(ref _stage, NotScheduled, Determining) == Determining)
            {
                return;
            }
        }

        // From here another processor may start: at once if something was queued meanwhile, or waits behind this item.
        if (Interlocked.CompareExchange(ref _stage, NotScheduled, Determining) == Scheduled)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_processor!, preferLocal: false);   // its queuing set Scheduled and left it to us
        }
        else if (!_work.IsEmpty)
        {
            ScheduleProcessor();
        }

        long start = Environment.TickCount64;
        while (true)
        {
            item.Execute();

            // A processor that has run long, behind a stream of events or slow handlers, gives its thread back to the
            // pool's other work, and what is left goes to another.
            if (Environment.TickCount64 - start >= 15)
            {
                if (!_work.IsEmpty)
                {
                    ScheduleProcessor();
                }
                return;
            }

            if (!_work.TryDequeue(out item))
            {
                return;
            }
            if (!_work.IsEmpty)
            {
                ScheduleProcessor();   // more behind this item: another processor takes it while this one runs
            }
        }
    }

    private sealed class Processor(Reactor reactor) : IThreadPoolWorkItem
    {
        void IThreadPoolWorkItem.Execute() => reactor.Process();
    }
}
