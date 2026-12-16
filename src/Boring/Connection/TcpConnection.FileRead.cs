using static Boring.Native;

namespace Boring;

/// <summary>
/// Reading a file straight into write segments, where the next send picks it up: no intermediate buffer, no copy. One
/// preadv on the caller's thread fills as many segments as the read takes, so one that waits for the disk holds that
/// thread and no other.
/// </summary>
public sealed unsafe partial class TcpConnection
{
    /// <summary>
    /// Reads up to <paramref name="len"/> bytes of <paramref name="fileFd"/> from <paramref name="fileOffset"/> and stages
    /// them after what was written before, as <see cref="Write"/> would: a header framed first and the body read after it
    /// go in one flush. One call reads into at most 1,024 segments, the most one preadv fills; call again for the rest.
    /// </summary>
    /// <remarks>
    /// Cleartext only: the bytes go on the wire as read. Over TLS, only where the kernel encrypts
    /// (<c>TlsSession.KernelTx</c>); otherwise write through the session.
    /// </remarks>
    /// <returns>
    /// The bytes read and staged; 0 at end of file; or a negative errno, with nothing staged, -EPIPE (-32) once the
    /// connection has closed.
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
        if (len == 0)
        {
            return new ValueTask<int>(0);
        }

        // The room: what the last segment has left, then new segments for the rest, as many as one preadv fills.
        int rentedFrom = _segmentCount;
        int lastRoom = _segmentCount == 0 ? 0 : _segments[_segmentCount - 1].Capacity - _segments[_segmentCount - 1].Length;
        int start = lastRoom > 0 ? _segmentCount - 1 : _segmentCount;
        long rest = (long)len - lastRoom;
        int segmentSize = _writePool.BufferSize;
        int rent = rest <= 0 ? 0 : (int)Math.Min((rest + segmentSize - 1) / segmentSize, IOV_MAX - (rentedFrom - start));
        for (int i = 0; i < rent; i++)
        {
            AddSegment(segmentSize);
        }

        int count = _segmentCount - start;
        iovec* iov = stackalloc iovec[count];
        long room = 0;
        for (int i = 0; i < count; i++)
        {
            ref WriteSegment segment = ref _segments[start + i];
            int take = (int)Math.Min(segment.Capacity - segment.Length, len - room);
            iov[i].iov_base = segment.Ptr + segment.Length;
            iov[i].iov_len = (nuint)take;
            room += take;
        }

        nint n;
        int errno = 0;
        do
        {
            n = preadv(fileFd, iov, count, fileOffset);
        }
        while (n < 0 && (errno = Errno) == EINTR);

        if (n < 0)
        {
            ReturnSegments(rentedFrom);
            return new ValueTask<int>(-errno);
        }

        // Staged segment by segment, as far as the read reached; the new segments it didn't reach go back.
        long left = n;
        int reached = start;
        for (int i = 0; i < count && left > 0; i++)
        {
            int got = (int)Math.Min(left, (long)iov[i].iov_len);
            _segments[start + i].Length += got;
            left -= got;
            reached = start + i + 1;
        }
        _written += (int)n;
        ReturnSegments(Math.Max(reached, rentedFrom));
        return new ValueTask<int>((int)n);
    }
}
