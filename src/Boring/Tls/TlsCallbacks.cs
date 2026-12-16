using System.Runtime.InteropServices;

namespace Boring.Tls;

/// <summary>
/// What BoringSSL calls back into mid-handshake. None may throw: an exception crossing BoringSSL's frame ends the process.
/// </summary>
internal static class TlsCallbacks
{
    /// <summary>The SSL ex_data slot holding a GCHandle to the connection's <see cref="TlsSession"/>, for the keylog callback.</summary>
    public static readonly int SessionIndex = BoringSsl.SSL_get_ex_new_index(0, 0, 0, 0, 0);

    /// <summary>There is no passphrase: zero bytes fails the key load with an ordinary error.</summary>
    [UnmanagedCallersOnly]
    public static int NoPassphrase(nint buf, int size, int rwflag, nint userdata) => 0;

    /// <summary>
    /// Picks the context for the name the client asked for. OK only for a name that was matched; anything else is NOACK,
    /// which declines the extension and keeps the default certificate without failing the handshake.
    /// </summary>
    [UnmanagedCallersOnly]
    public static unsafe int ServerName(nint ssl, nint alert, nint arg)
    {
        try
        {
            // One read of the slot, so a rotation is wholly before or after it.
            if (arg == 0 || GCHandle.FromIntPtr(arg).Target is not CertificateSlot slot
                || slot.Current?.ByHost is not { } byHost)
            {
                return BoringSsl.SSL_TLSEXT_ERR_NOACK;
            }

            nint namePtr = BoringSsl.SSL_get_servername(ssl, BoringSsl.TLSEXT_NAMETYPE_host_name);
            if (namePtr == 0)
            {
                return BoringSsl.SSL_TLSEXT_ERR_NOACK;
            }

            // BoringSSL's own copy of the name, NUL-terminated and already checked for length and embedded NULs.
            nint hostCtx = byHost.Find(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)namePtr));

            if (hostCtx == 0)
            {
                return BoringSsl.SSL_TLSEXT_ERR_NOACK;
            }

            if (BoringSsl.SSL_set_SSL_CTX(ssl, hostCtx) == 0)
            {
                return BoringSsl.SSL_TLSEXT_ERR_NOACK;
            }
        }
        catch
        {
            return BoringSsl.SSL_TLSEXT_ERR_NOACK;
        }

        return BoringSsl.SSL_TLSEXT_ERR_OK;
    }

    /// <summary>Takes the TLS 1.3 traffic secrets onto the session, for the kTLS handoff.</summary>
    [UnmanagedCallersOnly]
    public static void Keylog(nint ssl, nint line)
    {
        try
        {
            KeylogCore(ssl, line);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[tls] keylog callback faulted: {e}");
        }
    }

    private static unsafe void KeylogCore(nint ssl, nint line)
    {
        // Read in place: a string of the line would keep the secret where nothing can zero it.
        ReadOnlySpan<byte> text = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)line);

        bool server = text.StartsWith("SERVER_TRAFFIC_SECRET_0 "u8);
        bool client = text.StartsWith("CLIENT_TRAFFIC_SECRET_0 "u8);
        if (!server && !client)
        {
            return;
        }

        nint data = BoringSsl.SSL_get_ex_data(ssl, SessionIndex);
        if (data == 0 || GCHandle.FromIntPtr(data).Target is not TlsSession session)
        {
            return;
        }

        byte[]? secret = TrafficSecret(text);
        if (secret is null)
        {
            return;
        }

        if (server)
        {
            session.ServerSecret = secret;
        }
        else
        {
            session.ClientSecret = secret;
        }
    }

    // The secret ending a "<SIDE>_TRAFFIC_SECRET_0 <client_random_hex> <secret_hex>" line.
    private static byte[]? TrafficSecret(ReadOnlySpan<byte> line)
    {
        int lastSpace = line.LastIndexOf((byte)' ');
        return lastSpace <= 0 ? null : Convert.FromHexString(line[(lastSpace + 1)..].TrimEnd(" \r\n"u8));
    }

    /// <summary>Server preference: the first of our protocols the client also offered, or NOACK to go on without ALPN.</summary>
    [UnmanagedCallersOnly]
    public static unsafe int AlpnSelect(nint ssl, nint outPtr, nint outLen, nint inPtr, uint inLen, nint arg)
    {
        try
        {
            return AlpnSelectCore(outPtr, outLen, inPtr, inLen, arg);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[tls] alpn callback faulted: {e}");
            return BoringSsl.SSL_TLSEXT_ERR_NOACK;
        }
    }

    private static unsafe int AlpnSelectCore(nint outPtr, nint outLen, nint inPtr, uint inLen, nint arg)
    {
        if (arg == 0 || GCHandle.FromIntPtr(arg).Target is not byte[] wire)
        {
            return BoringSsl.SSL_TLSEXT_ERR_NOACK;
        }

        // The answer points into the client's list, which outlives the callback.
        var offered = new ReadOnlySpan<byte>((void*)inPtr, (int)inLen);

        int ours = 0;
        while (ours < wire.Length)
        {
            int wantLength = wire[ours];
            ReadOnlySpan<byte> want = wire.AsSpan(ours + 1, wantLength);

            int theirs = 0;
            while (theirs < offered.Length)
            {
                int haveLength = offered[theirs];
                if (theirs + 1 + haveLength > offered.Length)
                {
                    break;   // malformed offer list
                }

                if (haveLength == wantLength && offered.Slice(theirs + 1, haveLength).SequenceEqual(want))
                {
                    *(nint*)outPtr = inPtr + theirs + 1;
                    *(byte*)outLen = (byte)haveLength;
                    return BoringSsl.SSL_TLSEXT_ERR_OK;
                }
                theirs += 1 + haveLength;
            }

            ours += 1 + wantLength;
        }

        return BoringSsl.SSL_TLSEXT_ERR_NOACK;
    }
}
