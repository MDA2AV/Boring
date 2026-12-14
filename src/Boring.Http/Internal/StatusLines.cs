using System.Text;

namespace Boring.Http;

/// <summary>"HTTP/1.1 200 OK\r\n" and the like, made once per status.</summary>
internal static class StatusLines
{
    private static readonly byte[]?[] s_lines = new byte[600][];

    public static byte[] For(int status)
    {
        if ((uint)status < (uint)s_lines.Length && s_lines[status] is { } line)
        {
            return line;
        }

        line = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {Reason(status)}\r\n");
        if ((uint)status < (uint)s_lines.Length)
        {
            s_lines[status] = line;
        }
        return line;
    }

    public static string Reason(int status) => status switch
    {
        100 => "Continue",
        101 => "Switching Protocols",
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        204 => "No Content",
        206 => "Partial Content",
        301 => "Moved Permanently",
        302 => "Found",
        303 => "See Other",
        304 => "Not Modified",
        307 => "Temporary Redirect",
        308 => "Permanent Redirect",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        409 => "Conflict",
        410 => "Gone",
        411 => "Length Required",
        413 => "Content Too Large",
        414 => "URI Too Long",
        415 => "Unsupported Media Type",
        417 => "Expectation Failed",
        422 => "Unprocessable Content",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        505 => "HTTP Version Not Supported",
        _ => "Unknown",
    };
}

/// <summary>The Date field, "Date: Sun, 14 Dec 2026 20:48:29 GMT\r\n", made once a second.</summary>
internal static class DateHeader
{
    private static byte[] s_current = Make();
    private static readonly Timer s_timer = new(static _ => Volatile.Write(ref s_current, Make()), null, 1000, 1000);

    public static ReadOnlySpan<byte> Current => Volatile.Read(ref s_current);

    private static byte[] Make() => Encoding.ASCII.GetBytes($"Date: {DateTime.UtcNow:R}\r\n");
}
