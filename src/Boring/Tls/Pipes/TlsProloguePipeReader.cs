using System.Buffers;
using System.IO.Pipelines;

namespace Boring.Tls;

/// <summary>
/// Under kTLS receive: serves the plaintext the handshake decrypted, which lives in the session rather than the receive
/// buffers, then gets out of the way. Once the caller has consumed past it, every read goes straight to the reader it wraps.
/// </summary>
/// <remarks>One reader at a time, on any thread.</remarks>
public sealed class TlsProloguePipeReader : PipeReader
{
    // While the carry is live, received bytes are copied into it and their buffers given back, so nothing pushes back on
    // the peer: a reader that examines without consuming is faulted past this.
    private const int MaxCarryBytes = 1 << 20;

    private readonly PipeReader _inner;
    private readonly TlsSession? _session;   // a TLS pipe's: its cancel ends the TLS layer first

    private byte[] _carry;
    private int _length;
    private int _consumed;
    private bool _needMore;         // the caller examined the whole carry without consuming all of it
    private bool _drained;          // the carry is gone: pure delegation from here
    private bool _completed;
    private bool _innerCompleted;   // an inner read reported the peer gone

    internal TlsProloguePipeReader(PipeReader inner, ReadOnlySpan<byte> prologue, TlsSession session)
        : this(inner, prologue)
    {
        _session = session;
    }

    public TlsProloguePipeReader(PipeReader inner, ReadOnlySpan<byte> prologue)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));

        if (prologue.IsEmpty)
        {
            _carry = [];
            _drained = true;
            return;
        }

        _carry = ArrayPool<byte>.Shared.Rent(prologue.Length);
        prologue.CopyTo(_carry);
        _length = prologue.Length;
    }

    /// <summary>True once this is a pass-through.</summary>
    public bool Drained => _drained;

    // Not async: an async pass-through would allocate a state machine for every read that waits.
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
        _drained ? _inner.ReadAsync(cancellationToken) : ReadCarryAsync(cancellationToken);

    private async ValueTask<ReadResult> ReadCarryAsync(CancellationToken cancellationToken)
    {
        // The unconsumed carry first, unless the caller examined all of it: then it needs more, and the same buffer again
        // would spin it.
        if (_consumed < _length && !_needMore)
        {
            return new ReadResult(Sequence(), isCanceled: false, isCompleted: _innerCompleted);
        }

        ReadResult next = await _inner.ReadAsync(cancellationToken);

        _needMore = false;
        _innerCompleted |= next.IsCompleted;
        Append(next.Buffer);
        _inner.AdvanceTo(next.Buffer.End);

        return new ReadResult(Sequence(), next.IsCanceled, _innerCompleted);
    }

    public override bool TryRead(out ReadResult result)
    {
        if (_drained)
        {
            return _inner.TryRead(out result);
        }

        if (_consumed < _length && !_needMore)
        {
            result = new ReadResult(Sequence(), isCanceled: false, isCompleted: _innerCompleted);
            return true;
        }

        if (_inner.TryRead(out ReadResult next))
        {
            _needMore = false;
            _innerCompleted |= next.IsCompleted;
            Append(next.Buffer);
            _inner.AdvanceTo(next.Buffer.End);
            result = new ReadResult(Sequence(), next.IsCanceled, _innerCompleted);
            return true;
        }

        result = default;
        return false;
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        if (_drained)
        {
            _inner.AdvanceTo(consumed, examined);
            return;
        }

        // One segment over the carry array, whose positions are offsets into the array itself: an assignment, not a sum.
        _consumed = consumed.GetInteger();

        _needMore = _consumed < _length && examined.GetInteger() >= _length;

        if (_consumed < _length)
        {
            return;
        }

        Release();   // all consumed: a pass-through from here
    }

    /// <summary>A TLS pipe's reader ends the TLS layer first; otherwise the cancel goes to the reader this wraps.</summary>
    public override void CancelPendingRead()
    {
        if (_session is not null)
        {
            _session.CancelEnd();
        }
        else
        {
            _inner.CancelPendingRead();
        }
    }

    public override void Complete(Exception? exception = null)
    {
        if (_completed)
        {
            return;
        }
        _completed = true;

        Release();
        _inner.Complete(exception);
    }

    private ReadOnlySequence<byte> Sequence() => new(_carry.AsMemory(_consumed, _length - _consumed));

    private void Append(in ReadOnlySequence<byte> more)
    {
        int extra = (int)more.Length;
        if (extra == 0)
        {
            return;
        }

        if (_consumed > 0)
        {
            _carry.AsSpan(_consumed, _length - _consumed).CopyTo(_carry);
            _length -= _consumed;
            _consumed = 0;
        }

        if (_length + extra > MaxCarryBytes)
        {
            throw new IOException(
                $"the handshake carry reached {MaxCarryBytes} bytes without the reader consuming any of it; "
                + "refusing to buffer more");
        }

        if (_carry.Length - _length < extra)
        {
            byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(_carry.Length * 2, _length + extra));
            _carry.AsSpan(0, _length).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(_carry);
            _carry = grown;
        }

        more.CopyTo(_carry.AsSpan(_length));
        _length += extra;
    }

    private void Release()
    {
        if (_carry.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_carry);
        }
        _carry = [];
        _length = 0;
        _consumed = 0;
        _drained = true;
    }
}
