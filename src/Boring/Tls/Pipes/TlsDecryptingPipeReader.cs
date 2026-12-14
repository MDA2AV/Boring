using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using Boring.Utils;

namespace Boring.Tls;

/// <summary>
/// The read half when BoringSSL decrypts. Nothing runs in the background: a read decrypts whatever has arrived, and when
/// that is not enough it parks on the connection, and the read's completion decrypts what arrives, on the pool thread that
/// received it. The connection therefore has a read parked only while the caller is waiting, exactly as with
/// <see cref="TcpConnectionPipeReader"/>.
///
/// That class is what a kTLS-RX connection uses - there the kernel has already decrypted, so plaintext is in the receive
/// buffers and no owned buffer is needed at all. Here plaintext does not exist there, so it lands in a Pipe this owns, used
/// purely as a buffer: pooled segments and the consumed/examined bookkeeping a PipeReader owes its caller.
/// </summary>
/// <remarks>One reader at a time, on any thread; decrypting takes the session's lock, so a writer can encrypt beside it.</remarks>
public sealed class TlsDecryptingPipeReader : PipeReader, IRecvListener
{
    private readonly TcpConnection _conn;
    private readonly TlsSession _session;
    private readonly Pipe _plain;

    private bool _ended;       // the buffer is complete: close_notify, a closed connection or a fault
    private bool _completed;   // the caller is done with this reader

    internal TlsDecryptingPipeReader(TcpConnection connection, TlsSession session)
    {
        _conn = connection ?? throw new ArgumentNullException(nameof(connection));
        _session = session ?? throw new ArgumentNullException(nameof(session));

        // A buffer, not a channel: no pause threshold, because nothing is decrypted beyond what a read asks for. Inline
        // schedulers, so the flush that delivers resumes the caller right there.
        _plain = new Pipe(new PipeOptions(
            readerScheduler: PipeScheduler.Inline,
            writerScheduler: PipeScheduler.Inline,
            pauseWriterThreshold: 0,
            resumeWriterThreshold: 0,
            useSynchronizationContext: false));

        // The client's first request usually rides in with its Finished flight, so the handshake has already decrypted it.
        // Miss this and the first request is silently dropped.
        ReadOnlySpan<byte> initial = _session.DrainPlaintext();
        if (!initial.IsEmpty)
        {
            _plain.Writer.Write(initial);
            Publish();
        }
        if (_session.Closed)
        {
            End(null);   // the peer's close_notify came in that flight too: nothing more will
        }
    }

    /// <summary>
    /// What has been decrypted, or a wait for more. <paramref name="cancellationToken"/> is ignored: to end a wait, abort
    /// the connection (<see cref="CancelPendingRead"/> or <see cref="TcpConnection.Abort()"/>).
    /// </summary>
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        ValueTask<ReadResult> read = _plain.Reader.ReadAsync();

        // Everything decrypted so far has been examined: decrypt more. The read completes inside the flush that delivers,
        // which may already have happened by the time this returns.
        if (!read.IsCompleted)
        {
            Fill();
        }

        return read;
    }

    /// <remarks>Returns what has been decrypted already; it never takes anything off the connection.</remarks>
    public override bool TryRead(out ReadResult result) => _plain.Reader.TryRead(out result);

    public override void AdvanceTo(SequencePosition consumed) => _plain.Reader.AdvanceTo(consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => _plain.Reader.AdvanceTo(consumed, examined);

    /// <summary>
    /// Ends the connection as TLS asks: a read or flush waiting on it ends as closed, then a close_notify after what was
    /// flushed, nothing more encrypted, and the FIN after the close_notify.
    /// </summary>
    public override void CancelPendingRead() => _session.CancelEnd();

    public override void Complete(Exception? exception = null)
    {
        _completed = true;
        _plain.Reader.Complete(exception);
    }

    /// <summary>
    /// Ends the buffer and releases a connection read the caller left parked, if any - against a peer that stays quiet
    /// nothing else ever would. <see cref="TlsConnectionDualPipe"/> calls it once its writer has ended.
    /// </summary>
    internal void Dispose()
    {
        _completed = true;
        End(null);                  // a read still waiting on the buffer sees the end of the stream
        _plain.Reader.Complete();

        if (_conn.ReadParked)
        {
            _conn.EndReads();       // completes the parked read; OnRecvReady finds the reader done
        }
    }

    // The caller waits on the buffer: decrypt what has arrived, and while that yields nothing - none arrived, or half a
    // record - park on the connection. Once parked, the read's completion goes on from here, on its own thread.
    private void Fill()
    {
        while (true)
        {
            if (!_conn.TryReadOrPark(this, out RecvSnapshot snapshot))
            {
                return;
            }
            if (Ingest(snapshot))
            {
                return;
            }
        }
    }

    void IRecvListener.OnParking()
    {
    }

    // A parked read completed: on the pool thread that received, or on the thread that ended the connection.
    void IRecvListener.OnRecvReady(RecvSnapshot snapshot)
    {
        if (!Ingest(snapshot))
        {
            Fill();   // half a record: wait for the rest
        }
    }

    // Decrypt every buffer the snapshot carries into the buffer and publish it. Returns whether the caller's read has been
    // completed - by plaintext, by the end of the stream, or because nobody is reading any more.
    //
    // A TLS fault ends the buffer WITH the exception, so every read from then on reports it: completing cleanly would make
    // a bad MAC or a truncated stream indistinguishable from the peer hanging up politely. close_notify is a clean end of
    // stream and a closed snapshot without one is the peer vanishing; both end it cleanly, and the caller can tell them
    // apart by TlsSession.Closed.
    private bool Ingest(in RecvSnapshot snapshot)
    {
        if (_ended || _completed)
        {
            ReturnAll(snapshot);
            return true;
        }

        int produced;
        try
        {
            produced = DecryptAvailable(snapshot, _plain.Writer);
        }
        catch (Exception e)
        {
            End(e);
            return true;
        }

        bool closed = _session.Closed || snapshot.IsClosed;
        if (produced == 0 && !closed)
        {
            return false;
        }

        if (produced > 0)
        {
            Publish();
        }
        if (closed)
        {
            End(null);
        }
        return true;
    }

    // Make what was just decrypted readable. With no pause threshold this never waits.
    private void Publish()
    {
        ValueTask<FlushResult> flush = _plain.Writer.FlushAsync();
        Debug.Assert(flush.IsCompleted, "a buffer with no pause threshold flushed asynchronously");
        flush.GetAwaiter().GetResult();
    }

    private void End(Exception? fault)
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        _plain.Writer.Complete(fault);
    }

    // Decrypt every buffer this snapshot carries, straight into the buffer. Each one goes back whatever happens: a decrypt
    // that throws must not strand it.
    private unsafe int DecryptAvailable(in RecvSnapshot snapshot, PipeWriter writer)
    {
        int produced = 0;

        while (_conn.TryGetItem(snapshot, out SpscRecvRing.Item item))
        {
            try
            {
                if (item.HasBuffer)
                {
                    produced += _session.DecryptInto(item.Ptr, item.Len, writer);
                }
            }
            finally
            {
                _conn.ReturnBuffer(in item);
            }
        }

        return produced;
    }

    private void ReturnAll(in RecvSnapshot snapshot)
    {
        while (_conn.TryGetItem(snapshot, out SpscRecvRing.Item item))
        {
            _conn.ReturnBuffer(in item);
        }
    }
}
