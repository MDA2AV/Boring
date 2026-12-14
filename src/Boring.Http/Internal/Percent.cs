using System.Buffers;
using System.Text;

namespace Boring.Http;

/// <summary>Percent-decoding into a string. A malformed escape is kept as it came; the bytes are read as UTF-8.</summary>
internal static class Percent
{
    public static string Decode(ReadOnlySpan<byte> raw, bool plusAsSpace)
    {
        if (raw.IndexOfAny((byte)'%', (byte)'+') < 0)
        {
            return Encoding.UTF8.GetString(raw);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(raw.Length);
        try
        {
            int n = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                byte b = raw[i];
                if (b == '%' && i + 2 < raw.Length && Hex(raw[i + 1]) >= 0 && Hex(raw[i + 2]) >= 0)
                {
                    rented[n++] = (byte)(Hex(raw[i + 1]) << 4 | Hex(raw[i + 2]));
                    i += 2;
                }
                else
                {
                    rented[n++] = b == '+' && plusAsSpace ? (byte)' ' : b;
                }
            }
            return Encoding.UTF8.GetString(rented, 0, n);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int Hex(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        _ => -1,
    };
}
