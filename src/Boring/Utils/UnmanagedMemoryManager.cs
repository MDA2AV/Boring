using System.Buffers;

namespace Boring.Utils;

/// <summary>A <see cref="Memory{T}"/> over a received buffer, which stays put: native memory needs no pinning.</summary>
public sealed unsafe class UnmanagedMemoryManager : MemoryManager<byte>
{
    private byte* _ptr;
    private int _length;

    public UnmanagedMemoryManager(byte* ptr, int length, int bid = -1)
    {
        _ptr = ptr;
        _length = length;
        Bid = bid;
    }

    /// <summary>The pooled buffer this covers, which <see cref="TcpConnection.ReturnBuffers"/> gives back.</summary>
    public int Bid { get; private set; }

    public byte* Pointer => _ptr;

    public int Length => _length;

    public void Reset(byte* ptr, int length, int bid)
    {
        _ptr = ptr;
        _length = length;
        Bid = bid;
    }

    public override Span<byte> GetSpan() => new(_ptr, _length);

    public override MemoryHandle Pin(int elementIndex = 0) => new(_ptr + elementIndex);

    public override void Unpin()
    {
    }

    protected override void Dispose(bool disposing)
    {
    }
}
