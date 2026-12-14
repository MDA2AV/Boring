using static Boring.Native;

namespace Boring;

/// <summary>
/// The connection's file-read facet: read a file straight into the write buffer, so a static file needs no intermediate
/// buffer and no copy - the bytes land where the next send picks them up. A pread on the caller's thread, which is a pool
/// thread: a read that has to wait for the disk holds that thread and no other.
/// </summary>
public sealed unsafe partial class TcpConnection
{
    /// <summary>
    /// Reads up to <paramref name="len"/> bytes of <paramref name="fileFd"/> from <paramref name="fileOffset"/> straight
    /// into the write buffer, where <see cref="GetSpan"/> would hand out <paramref name="len"/> bytes. The bytes are placed
    /// but not yet part of the pending write: commit them with <see cref="AdvanceWrite"/> before <see cref="FlushAsync"/>,
    /// and write nothing in between. Framing a header first, then reading the body after it, sends both in one flush.
    /// </summary>
    /// <remarks>
    /// <b>Cleartext only.</b> The bytes go on the wire as read, so this is for a plain connection, or a TLS connection whose
    /// records the kernel makes (<c>TlsSession.KernelTx</c>). Where BoringSSL encrypts, read into a buffer and write
    /// through the session (<c>TlsSession.Write</c>, or a <c>TlsConnectionDualPipe</c>).
    /// </remarks>
    /// <returns>
    /// The bytes read; 0 at end of file; or a negative errno: the read's own, or -EPIPE (-32) once the connection has closed,
    /// since nothing would ever send what it read.
    /// </returns>
    /// <exception cref="InvalidOperationException">A flush is in flight.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="len"/> is negative.</exception>
    public ValueTask<int> ReadFileAsync(int fileFd, int len, long fileOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(len);
        if (IsClosed)
        {
            return new ValueTask<int>(-EPIPE);
        }

        ThrowIfFlushing();
        MakeWriteSpace(len);

        while (true)
        {
            nint n;
            fixed (byte* p = &_write[_written])
            {
                n = pread(fileFd, p, (nuint)len, fileOffset);
            }

            if (n >= 0)
            {
                return new ValueTask<int>((int)n);
            }

            int errno = Errno;
            if (errno != EINTR)
            {
                return new ValueTask<int>(-errno);
            }
        }
    }

    /// <summary>Commits <paramref name="n"/> bytes <see cref="ReadFileAsync"/> placed, as part of the pending write.</summary>
    public void AdvanceWrite(int n) => Advance(n);
}
