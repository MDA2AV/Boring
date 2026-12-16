using static Boring.Native;

namespace Boring;

/// <summary>
/// Reading a file straight into the write buffer, where the next send picks it up: no intermediate buffer, no copy. A
/// pread on the caller's thread, so one that waits for the disk holds that thread and no other.
/// </summary>
public sealed unsafe partial class TcpConnection
{
    /// <summary>
    /// Reads up to <paramref name="len"/> bytes of <paramref name="fileFd"/> from <paramref name="fileOffset"/> into the
    /// write buffer, where <see cref="GetSpan"/> would hand them out. Commit them with <see cref="Advance"/> before the
    /// flush, writing nothing in between: a header framed first and the body read after it go in one flush.
    /// </summary>
    /// <remarks>
    /// Cleartext only: the bytes go on the wire as read. Over TLS, only where the kernel encrypts
    /// (<c>TlsSession.KernelTx</c>); otherwise write through the session.
    /// </remarks>
    /// <returns>The bytes read; 0 at end of file; or a negative errno, -EPIPE (-32) once the connection has closed.</returns>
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
}
