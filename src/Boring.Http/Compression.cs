using System.Buffers;
using System.IO.Compression;

namespace Boring.Http;

/// <summary>What <see cref="CompressionExtensions.UseCompression"/> compresses, and how hard.</summary>
public sealed class CompressionOptions
{
    /// <summary>Bodies smaller than this go as they are.</summary>
    public int MinimumSize { get; init; } = 256;

    /// <summary>For both encodings; Fastest is Brotli quality 1 and gzip's fastest level.</summary>
    public CompressionLevel Level { get; init; } = CompressionLevel.Fastest;

    /// <summary>Brotli for a client that accepts both, gzip otherwise.</summary>
    public bool PreferBrotli { get; init; } = true;

    /// <summary>The media types compressed, without parameters.</summary>
    public IReadOnlyList<string> MediaTypes { get; init; } =
    [
        "text/plain", "text/html", "text/css", "text/javascript", "text/xml", "text/csv",
        "application/json", "application/javascript", "application/xml", "image/svg+xml",
    ];
}

public static class CompressionExtensions
{
    /// <summary>
    /// Compresses answers with Brotli or gzip, as the request's Accept-Encoding allows: buffered bodies of the media types in
    /// <see cref="CompressionOptions.MediaTypes"/>, from <see cref="CompressionOptions.MinimumSize"/> up.
    /// </summary>
    public static HttpApp UseCompression(this HttpApp app, CompressionOptions? options = null)
    {
        CompressionOptions o = options ?? new CompressionOptions();
        return app.Use((context, next) =>
        {
            ValueTask pending = next(context);
            if (!pending.IsCompletedSuccessfully)
            {
                return After(pending, context, o);
            }
            pending.GetAwaiter().GetResult();
            Compress(context, o);
            return default;
        });

        static async ValueTask After(ValueTask pending, HttpContext context, CompressionOptions o)
        {
            await pending;
            Compress(context, o);
        }
    }

    private static void Compress(HttpContext context, CompressionOptions options)
    {
        HttpResponse response = context.Response;
        if (options.Level == CompressionLevel.NoCompression || !Compressible(response.ContentType, options) ||
            response.HasHeader("Content-Encoding"))
        {
            return;
        }

        // Whatever is chosen below, the answer depends on Accept-Encoding.
        response.AddHeader("Vary", "Accept-Encoding");
        if (response.Body.Length < options.MinimumSize ||
            !context.Request.Headers.TryGet("Accept-Encoding"u8, out ReadOnlySpan<byte> accept))
        {
            return;
        }

        bool br = Accepts(accept, "br"u8);
        bool gzip = Accepts(accept, "gzip"u8);
        if (br && (options.PreferBrotli || !gzip))
        {
            Brotli(response, options.Level);
        }
        else if (gzip)
        {
            Gzip(response, options.Level);
        }
    }

    private static void Brotli(HttpResponse response, CompressionLevel level)
    {
        ReadOnlySpan<byte> body = response.Body;
        int quality = level switch { CompressionLevel.Fastest => 1, CompressionLevel.SmallestSize => 11, _ => 4 };
        byte[] rented = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(body.Length));
        if (BrotliEncoder.TryCompress(body, rented, out int written, quality, window: 22) && written < body.Length)
        {
            response.ReplaceBody(rented, written);
            response.AddHeader("Content-Encoding", "br");
        }
        else
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void Gzip(HttpResponse response, CompressionLevel level)
    {
        ReadOnlySpan<byte> body = response.Body;
        var sink = new RentedStream(body.Length / 2 + 64);
        using (var gzip = new GZipStream(sink, level, leaveOpen: true))
        {
            gzip.Write(body);
        }

        if (sink.Length < body.Length)
        {
            response.ReplaceBody(sink.Detach(), (int)sink.Length);
            response.AddHeader("Content-Encoding", "gzip");
        }
        else
        {
            sink.Dispose();
        }
    }

    private static bool Compressible(string? contentType, CompressionOptions options)
    {
        if (contentType is null)
        {
            return false;
        }
        ReadOnlySpan<char> mediaType = contentType.AsSpan();
        int semicolon = mediaType.IndexOf(';');
        if (semicolon >= 0)
        {
            mediaType = mediaType[..semicolon];
        }
        mediaType = mediaType.Trim();
        foreach (string candidate in options.MediaTypes)
        {
            if (mediaType.Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether Accept-Encoding takes <paramref name="coding"/>: named, or covered by *, with a q above 0.</summary>
    private static bool Accepts(ReadOnlySpan<byte> accept, ReadOnlySpan<byte> coding)
    {
        bool? named = null;
        bool star = false;
        foreach (Range range in accept.Split((byte)','))
        {
            ReadOnlySpan<byte> item = accept[range].Trim(" \t"u8);
            ReadOnlySpan<byte> name = item;
            bool allowed = true;
            int semicolon = item.IndexOf((byte)';');
            if (semicolon >= 0)
            {
                name = item[..semicolon].Trim(" \t"u8);
                allowed = !IsZeroQ(item[(semicolon + 1)..]);
            }
            if (System.Text.Ascii.EqualsIgnoreCase(name, coding))
            {
                named = allowed;
            }
            else if (name.SequenceEqual("*"u8))
            {
                star = allowed;
            }
        }
        return named ?? star;
    }

    private static bool IsZeroQ(ReadOnlySpan<byte> parameters)
    {
        foreach (Range range in parameters.Split((byte)';'))
        {
            ReadOnlySpan<byte> p = parameters[range].Trim(" \t"u8);
            if (p.Length >= 2 && (p[0] | 0x20) == 'q' && p[1] == '=')
            {
                ReadOnlySpan<byte> q = p[2..];
                return q.Length > 0 && q.TrimEnd("0."u8).IsEmpty;
            }
        }
        return false;
    }

    /// <summary>A write-only stream into a rented array, which <see cref="Detach"/> hands over.</summary>
    private sealed class RentedStream(int capacity) : Stream
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(capacity, 256));
        private int _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_buffer.Length - _length < buffer.Length)
            {
                byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _length + buffer.Length));
                _buffer.AsSpan(0, _length).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }
            buffer.CopyTo(_buffer.AsSpan(_length));
            _length += buffer.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public byte[] Detach()
        {
            byte[] buffer = _buffer;
            _buffer = [];
            return buffer;
        }

        protected override void Dispose(bool disposing)
        {
            if (_buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = [];
            }
            base.Dispose(disposing);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
