using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Boring.Tls;

/// <summary>
/// Kernel TLS: derives the TLS 1.3 record keys from a traffic secret (HKDF-Expand-Label) and programs them into the
/// socket, after which plain sends carry plaintext and the kernel makes the records, or plain receives return plaintext.
/// </summary>
internal static unsafe class Ktls
{
    private const int SOL_TCP = 6;
    private const int TCP_ULP = 31;
    private const int SOL_TLS = 282;
    private const int TLS_TX = 1;
    private const int TLS_RX = 2;
    private const int TLS_SET_RECORD_TYPE = 1;
    private const int TLS_GET_RECORD_TYPE = 2;
    private const ushort TLS_1_3_VERSION = 0x0304;
    private const ushort TLS_CIPHER_AES_GCM_128 = 51;
    private const byte TLS_RECORD_TYPE_ALERT = 21;

    /// <summary>
    /// Throws unless this process can put the tls ULP on a socket. On an unconnected socket TCP_ULP finds the module,
    /// loading it if it may, then refuses with ENOTCONN; ENOENT means there is none.
    /// </summary>
    public static void EnsureAvailable()
    {
        int fd = Native.socket(Native.AF_INET, Native.SOCK_STREAM | Native.SOCK_CLOEXEC, 0);
        if (fd < 0)
        {
            throw new IOException("kTLS: could not open a socket to check for the kernel's 'tls' module");
        }

        int errno;
        try
        {
            ReadOnlySpan<byte> ulp = "tls"u8;
            fixed (byte* p = ulp)
            {
                errno = Native.setsockopt(fd, SOL_TCP, TCP_ULP, p, 3) == 0 ? 0 : Native.Errno;
            }
        }
        finally
        {
            Native.close(fd);
        }

        if (errno is not (0 or Native.ENOTCONN))
        {
            throw new IOException(
                $"KernelTx needs the kernel's 'tls' module, which this process cannot use (TCP_ULP: errno {errno}). "
                + "Load it (modprobe tls), or turn KernelTx off.");
        }
    }

    /// <summary>
    /// Puts the tls ULP on an accepted socket, which carries bytes as before until a direction is programmed. False when
    /// the socket has left ESTABLISHED (its peer's FIN is in, or it was reset): the connection keeps BoringSSL.
    /// </summary>
    public static bool Attach(int fd)
    {
        int errno;
        ReadOnlySpan<byte> ulp = "tls"u8;
        fixed (byte* p = ulp)
        {
            errno = Native.setsockopt(fd, SOL_TCP, TCP_ULP, p, 3) == 0 ? 0 : Native.Errno;
        }

        if (errno == 0)
        {
            return true;
        }
        if (errno == Native.ENOTCONN)
        {
            return false;
        }

        throw new IOException(errno == Native.ENOENT
            ? $"kTLS: TCP_ULP failed (errno {errno}); is the 'tls' kernel module available?"
            : $"kTLS: TCP_ULP failed (errno {errno})");
    }

    /// <summary>tls12_crypto_info_aes_gcm_128, as the kernel lays it out (40 bytes).</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct CryptoInfoAesGcm128
    {
        public ushort Version;
        public ushort CipherType;
        public fixed byte Iv[8];
        public fixed byte Key[16];
        public fixed byte Salt[4];
        public fixed byte RecSeq[8];
    }

    /// <summary>
    /// The kernel decrypts from here, with keys from the client traffic secret. <paramref name="recordSequence"/> counts
    /// the records the handshake already consumed: the sequence number is part of the nonce, so a wrong one fails every record.
    /// </summary>
    public static void EnableRx(int fd, byte[] clientTrafficSecret, ulong recordSequence)
        => Program(fd, TLS_RX, "TLS_RX", clientTrafficSecret, recordSequence);

    /// <summary>
    /// The kernel encrypts from here, at record sequence 0: with session tickets off, no server record went out under the
    /// application key before. Before EnableRx: a socket receiving through the kernel and not sending through it would
    /// send cleartext.
    /// </summary>
    public static void EnableTx(int fd, byte[] serverTrafficSecret)
        => Program(fd, TLS_TX, "TLS_TX", serverTrafficSecret, recordSequence: 0);

    /// <summary>
    /// Reads the record a kTLS receive stopped at with EIO, which isn't application data: true when it is the peer's
    /// close_notify. The record's type comes in a control message.
    /// </summary>
    public static bool ReadCloseNotify(int fd)
    {
        byte* alert = stackalloc byte[3];   // a byte past an alert: a record holding more isn't one

        const int cmsgSpace = 24;   // CMSG_SPACE(1)
        byte* control = stackalloc byte[cmsgSpace];
        new Span<byte>(control, cmsgSpace).Clear();

        var iov = new Native.iovec { iov_base = alert, iov_len = 3 };
        var msg = new Native.msghdr
        {
            msg_iov = &iov,
            msg_iovlen = 1,
            msg_control = control,
            msg_controllen = cmsgSpace,
        };

        if (Native.recvmsg(fd, &msg, Native.MSG_DONTWAIT) != 2)
        {
            return false;
        }

        return *(int*)(control + 8) == SOL_TLS                 // cmsg_level
            && *(int*)(control + 12) == TLS_GET_RECORD_TYPE    // cmsg_type
            && control[16] == TLS_RECORD_TYPE_ALERT            // CMSG_DATA[0]: the record's type
            && alert[1] == 0;                                  // description: close_notify
    }

    // Both directions: derive the AES-128-GCM key and nonce, program them, and zero every copy of the key material.
    private static void Program(int fd, int optname, string what, byte[] trafficSecret, ulong recordSequence)
    {
        byte[] key = ExpandLabel(trafficSecret, "key", 16);
        byte[] nonce = ExpandLabel(trafficSecret, "iv", 12);

        var info = new CryptoInfoAesGcm128
        {
            Version = TLS_1_3_VERSION,
            CipherType = TLS_CIPHER_AES_GCM_128,
        };

        try
        {
            for (int i = 0; i < 16; i++) info.Key[i] = key[i];
            for (int i = 0; i < 4; i++) info.Salt[i] = nonce[i];      // nonce[0..4]
            for (int i = 0; i < 8; i++) info.Iv[i] = nonce[4 + i];    // nonce[4..12]

            for (int i = 0; i < 8; i++)
            {
                info.RecSeq[i] = (byte)(recordSequence >> ((7 - i) * 8));   // big-endian
            }

            if (Native.setsockopt(fd, SOL_TLS, optname, &info, (uint)sizeof(CryptoInfoAesGcm128)) != 0)
            {
                throw new IOException($"kTLS: {what} failed (errno {Native.Errno})");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(trafficSecret);
            CryptoInfoAesGcm128* ip = &info;
            CryptographicOperations.ZeroMemory(new Span<byte>(ip, sizeof(CryptoInfoAesGcm128)));
        }
    }

    /// <summary>
    /// Sends the close_notify through the kernel, which seals it with the session's keys. False when the socket had no room
    /// or the connection is gone: the FIN then goes without it.
    /// </summary>
    public static bool SendCloseNotify(int fd) => Native.sendmsg(fd, (Native.msghdr*)CloseNotifyMsg, Native.MSG_NOSIGNAL | Native.MSG_DONTWAIT) == 2;

    // The close_notify as a msghdr, built once for the process and never freed: the kernel only reads it.
    private static readonly nint CloseNotifyMsg = BuildCloseNotifyMsg();

    private static nint BuildCloseNotifyMsg()
    {
        // msghdr (56) | iovec (16) | cmsg (CMSG_SPACE(1) = 24) | the alert (2), in one zeroed block.
        byte* block = (byte*)NativeMemory.AllocZeroed(56 + 16 + 24 + 8);
        var msg = (Native.msghdr*)block;
        var iov = (Native.iovec*)(block + 56);
        byte* control = block + 72;
        byte* alert = block + 96;

        alert[0] = 1;   // level: warning
        alert[1] = 0;   // description: close_notify
        *(nuint*)(control + 0) = 17;                    // cmsg_len: CMSG_LEN(1)
        *(int*)(control + 8) = SOL_TLS;                 // cmsg_level
        *(int*)(control + 12) = TLS_SET_RECORD_TYPE;    // cmsg_type
        control[16] = TLS_RECORD_TYPE_ALERT;            // CMSG_DATA[0]: this record is an alert

        iov->iov_base = alert;
        iov->iov_len = 2;
        msg->msg_iov = iov;
        msg->msg_iovlen = 1;
        msg->msg_control = control;
        msg->msg_controllen = 24;
        return (nint)block;
    }

    // RFC 8446 HKDF-Expand-Label, with an empty context.
    private static byte[] ExpandLabel(byte[] secret, string label, int length)
    {
        string full = "tls13 " + label;
        var info = new byte[2 + 1 + full.Length + 1];
        info[0] = (byte)(length >> 8);
        info[1] = (byte)length;
        info[2] = (byte)full.Length;
        for (int i = 0; i < full.Length; i++) info[3 + i] = (byte)full[i];
        info[^1] = 0;

        return HKDF.Expand(HashAlgorithmName.SHA256, secret, length, info);
    }
}
