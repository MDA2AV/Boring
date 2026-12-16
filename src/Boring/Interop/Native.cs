using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Boring;

/// <summary>The libc calls, constants and structures the engine uses, as Linux defines them on x64 and arm64.</summary>
internal static unsafe class Native
{
    public const int EPERM = 1, ENOENT = 2, EINTR = 4, EIO = 5, EAGAIN = 11, ENOMEM = 12, ENFILE = 23, EMFILE = 24, EPIPE = 32;
    public const int ENONET = 64, EPROTO = 71, ENOPROTOOPT = 92, EOPNOTSUPP = 95, ENETDOWN = 100, ENETUNREACH = 101;
    public const int ECONNABORTED = 103, ENOBUFS = 105, ENOTCONN = 107, EHOSTDOWN = 112, EHOSTUNREACH = 113;

    public const int EPOLL_CLOEXEC = 0x80000, EPOLL_CTL_ADD = 1;
    public const uint EPOLLIN = 0x001, EPOLLOUT = 0x004, EPOLLERR = 0x008, EPOLLHUP = 0x010, EPOLLRDHUP = 0x2000, EPOLLET = 1u << 31;

    public const int AF_INET = 2, AF_INET6 = 10;
    public const int SOCK_STREAM = 1, SOCK_NONBLOCK = 0x800, SOCK_CLOEXEC = 0x80000;
    public const int SOL_SOCKET = 1, SO_REUSEADDR = 2, SO_REUSEPORT = 15;
    public const int IPPROTO_TCP = 6, TCP_NODELAY = 1, IPPROTO_IPV6 = 41, IPV6_V6ONLY = 26;
    public const int MSG_DONTWAIT = 0x40, MSG_NOSIGNAL = 0x4000;
    public const int IOV_MAX = 1024;   // the most iovecs one sendmsg takes (the kernel's UIO_MAXIOV)
    public const int SHUT_WR = 1, SHUT_RDWR = 2;
    public const int EFD_NONBLOCK = 0x800, EFD_CLOEXEC = 0x80000;

    [DllImport("libc", SetLastError = true)] public static extern int epoll_create1(int flags);
    [DllImport("libc", SetLastError = true)] public static extern int epoll_ctl(int epfd, int op, int fd, byte* ev);
    [DllImport("libc", SetLastError = true)] public static extern int epoll_wait(int epfd, byte* events, int maxEvents, int timeout);
    [DllImport("libc", SetLastError = true)] public static extern int socket(int domain, int type, int protocol);
    [DllImport("libc", SetLastError = true)] public static extern int setsockopt(int fd, int level, int name, void* value, uint length);
    [DllImport("libc", SetLastError = true)] public static extern int getsockopt(int fd, int level, int name, void* value, uint* length);
    [DllImport("libc", SetLastError = true)] public static extern int bind(int fd, byte* address, uint length);
    [DllImport("libc", SetLastError = true)] public static extern int listen(int fd, int backlog);
    [DllImport("libc", SetLastError = true)] public static extern int getsockname(int fd, byte* address, uint* length);
    [DllImport("libc", SetLastError = true)] public static extern int accept4(int fd, byte* address, uint* length, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint recv(int fd, byte* buffer, nuint length, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint send(int fd, byte* buffer, nuint length, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint recvmsg(int fd, msghdr* message, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint sendmsg(int fd, msghdr* message, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint preadv(int fd, iovec* iov, int count, long offset);
    [DllImport("libc", SetLastError = true)] public static extern int shutdown(int fd, int how);
    [DllImport("libc", SetLastError = true)] public static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] public static extern int eventfd(uint initial, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint read(int fd, byte* buffer, nuint length);
    [DllImport("libc", SetLastError = true)] public static extern nint write(int fd, byte* buffer, nuint length);

#pragma warning disable CS8981 // the libc names
    public struct iovec
    {
        public void* iov_base;
        public nuint iov_len;
    }

    public struct msghdr
    {
        public void* msg_name;
        public uint msg_namelen;
        public iovec* msg_iov;
        public nuint msg_iovlen;
        public void* msg_control;
        public nuint msg_controllen;
        public int msg_flags;
    }
#pragma warning restore CS8981

    public static int Errno => Marshal.GetLastPInvokeError();

    /// <summary>A millisecond clock for the timeouts, which only need ticks of a quarter second.</summary>
    public static long MonotonicMs => Environment.TickCount64;

    public static IOException Failure(string call, int errno) =>
        new($"{call} failed: {Marshal.GetPInvokeErrorMessage(errno)} (errno {errno})");

    public static int SetInt(int fd, int level, int name, int value) => setsockopt(fd, level, name, &value, sizeof(int));

    // struct epoll_event is packed on x86 and x64 (12 bytes) and naturally aligned elsewhere (16).
    private static readonly bool s_packed = RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86;
    public static readonly int EpollEventSize = s_packed ? 12 : 16;
    private static readonly int s_dataOffset = s_packed ? 4 : 8;

    public static uint EventMask(byte* events, int i) => *(uint*)(events + i * EpollEventSize);

    public static ulong EventData(byte* events, int i) => Unsafe.ReadUnaligned<ulong>(events + i * EpollEventSize + s_dataOffset);

    public static int EpollAdd(int epfd, int fd, uint mask, ulong data)
    {
        byte* ev = stackalloc byte[16];
        *(uint*)ev = mask;
        Unsafe.WriteUnaligned(ev + s_dataOffset, data);
        return epoll_ctl(epfd, EPOLL_CTL_ADD, fd, ev);
    }

    // sockaddr_in (16 bytes) or sockaddr_in6 (28), the port in network order.
    public static uint WriteSockAddr(IPEndPoint endPoint, byte* address)
    {
        new Span<byte>(address, 28).Clear();
        address[2] = (byte)(endPoint.Port >> 8);
        address[3] = (byte)endPoint.Port;

        if (endPoint.AddressFamily == AddressFamily.InterNetworkV6)
        {
            *(ushort*)address = AF_INET6;
            endPoint.Address.TryWriteBytes(new Span<byte>(address + 8, 16), out _);
            *(uint*)(address + 24) = (uint)endPoint.Address.ScopeId;
            return 28;
        }

        *(ushort*)address = AF_INET;
        endPoint.Address.TryWriteBytes(new Span<byte>(address + 4, 4), out _);
        return 16;
    }

    public static int ReadPort(byte* address) => (address[2] << 8) | address[3];
}
