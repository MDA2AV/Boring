using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;

namespace Boring.Tls;

/// <summary>
/// The read half when BoringSSL decrypts. Nothing runs in the background: a read decrypts what has arrived, parks on the
/// connection when that isn't enough, and the parked read's completion decrypts on the pool thread that received. The
/// plaintext lands in a <see cref="Pipe"/> used only as a buffer, for the consumed/examined bookkeeping a PipeReader owes.
/// (Under kTLS receive, <see cref="TcpConnectionPipeReader"/> is used instead.)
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

        // No pause threshold, since nothing is decrypted beyond what a read asks for; inline schedulers, so the flush that
        // delivers resumes the caller right there.
        _plain = new Pipe(new PipeOptions(
            readerScheduler: PipeScheduler.Inline,
            writerScheduler: PipeScheduler.Inline,
            pauseWriterThreshold: 0,
            resumeWriterThreshold: 0,
            useSynchronizationContext: false));

        // The client's first request usually comes with its Finished, so the handshake decrypted it already.
        ReadOnlySpan<byte> initial = _session.DrainPlaintext();
        if (!initial.IsEmpty)
        {
            _plain.Writer.Write(initial);
            Publish();
        }
        if (_session.Closed)
        {
            End(null);
        }
    }

    /// <summary>
    /// What has been decrypted, or a wait for more. <paramref name="cancellationToken"/> is ignored: to end a wait, cancel
    /// or abort the connection.
    /// </summary>
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        ValueTask<ReadResult> read = _plain.Reader.ReadAsync();

        // Everything decrypted has been examined: decrypt more. The read completes inside the flush that delivers, which
        // may have happened by the time this returns.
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

    /// <summary>Ends the connection as TLS asks: what waits ends as closed, then a close_notify after what was flushed, then the FIN.</summary>
    public override void CancelPendingRead() => _session.CancelEnd();

    public override void Complete(Exception? exception = null)
    {
        _completed = true;
        _plain.Reader.Complete(exception);
    }

    /// <summary>Ends the buffer, and releases a read left parked on a quiet peer, which nothing else would.</summary>
    internal void Dispose()
    {
        _completed = true;
        End(null);
        _plain.Reader.Complete();

        if (_conn.ReadParked)
        {
            _conn.EndReads();   // completes the parked read, and OnRecvReady finds the reader done
        }
    }

    // Decrypts what has arrived, and parks on the connection while that yields nothing (none arrived, or half a record).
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

    void IRecvListener.OnRecvReady(RecvSnapshot snapshot)
    {
        if (!Ingest(snapshot))
        {
            Fill();   // half a record: wait for the rest
        }
    }

    // Decrypts the snapshot into the buffer and publishes it. True once the caller's read is completed: by plaintext, by
    // the end of the stream, or because nobody reads any more. A TLS fault ends the buffer with the exception, so it isn't
    // taken for a clean end; a close_notify or a plain FIN ends it cleanly, and TlsSession.Closed tells them apart.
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

    // With no pause threshold this never waits.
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

    // Every buffer goes back whatever happens: a decrypt that throws must not strand it.
    private int DecryptAvailable(in RecvSnapshot snapshot, PipeWriter writer)
    {
        int produced = 0;

        while (_conn.TryGetItem(snapshot, out RecvItem item))
        {
            try
            {
                produced += _session.DecryptInto(item.AsSpan(), writer);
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
        while (_conn.TryGetItem(snapshot, out RecvItem item))
        {
            _conn.ReturnBuffer(in item);
        }
    }
}
