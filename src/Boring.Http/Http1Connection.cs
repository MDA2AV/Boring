using System.Buffers;
using System.IO.Pipelines;
using Glyph11;
using Glyph11.Parser;
using Glyph11.Parser.UltraHardened;
using Glyph11.Validation;

namespace Boring.Http;

/// <summary>
/// One connection's requests, in order. A request is taken whole, head and body, before it runs; until it has all
/// arrived it stays in the pipe and is parsed again from its start when more comes. Answers to whatever arrived together
/// go out in one flush, and an answer waits for none that comes after it.
/// </summary>
internal sealed class Http1Connection
{
    private enum Framed : byte { Incomplete, Complete, Refused }

    private readonly HttpApp _app;
    private readonly IDuplexPipe _pipe;
    private readonly HttpContext _context;
    private byte[]? _body;          // a body that had to be copied or decoded, rented
    private bool _continueSent;     // for the request still arriving

    public Http1Connection(HttpApp app, IDuplexPipe pipe, bool isTls, ushort localPort)
    {
        _app = app;
        _pipe = pipe;
        _context = new HttpContext(app.RouteParameters, isTls, localPort);
    }

    public async Task ServeAsync()
    {
        PipeReader input = _pipe.Input;
        PipeWriter output = _pipe.Output;
        try
        {
            while (true)
            {
                ReadResult read = await input.ReadAsync();
                ReadOnlySequence<byte> buffer = read.Buffer;
                bool close = false;

                while (!close)
                {
                    Framed framed = Frame(buffer, output, out long length, out int refusal);
                    if (framed == Framed.Incomplete)
                    {
                        break;
                    }
                    if (framed == Framed.Refused)
                    {
                        WriteRefusal(output, refusal);
                        close = true;
                        break;
                    }

                    close = await RunAsync(output);
                    buffer = buffer.Slice(length);
                    ReturnBody();
                    _continueSent = false;
                }

                // The rest is a request still arriving: examined to the end, so the next read waits for more of it.
                input.AdvanceTo(buffer.Start, buffer.End);
                if (output.UnflushedBytes > 0)
                {
                    FlushResult flushed = await output.FlushAsync();
                    if (flushed.IsCompleted)
                    {
                        return;
                    }
                }

                // Returning ends the connection: the FIN goes out behind the flush.
                if (close || read.IsCompleted || read.IsCanceled)
                {
                    return;
                }
            }
        }
        finally
        {
            ReturnBody();
            _context.Release();
        }
    }

    /// <summary>Whether a whole request is at the start of <paramref name="buffer"/>, and how long it is.</summary>
    private Framed Frame(ReadOnlySequence<byte> buffer, PipeWriter output, out long length, out int refusal)
    {
        length = 0;
        refusal = 0;
        if (buffer.IsEmpty)
        {
            return Framed.Incomplete;
        }

        HttpOptions options = _app.Options;
        HttpRequest request = _context.Request;
        try
        {
            ReadOnlySequence<byte> view = buffer;
            if (!UltraHardenedParser.TryParseRequestHeader(ref view, request.Parsed, options.Limits, out int head))
            {
                // Glyph11 waits for the end of a header block however long it gets; the limit is held here.
                if (buffer.Length > options.Limits.MaxTotalHeaderBytes)
                {
                    refusal = 431;
                    return Framed.Refused;
                }
                return Framed.Incomplete;
            }

            request.IsHttp10 = request.Parsed.Version.Span.SequenceEqual("HTTP/1.0"u8);
            BodyFramingResult framing = BodyFramingDetector.DetectBodyFraming(request.Parsed);
            switch (framing.Framing)
            {
                case BodyFraming.None:
                    request.Body = default;
                    length = head;
                    return Framed.Complete;

                case BodyFraming.ContentLength:
                    long size = framing.ContentLength;
                    if (size > options.MaxRequestBodySize)
                    {
                        refusal = 413;
                        return Framed.Refused;
                    }
                    if (buffer.Length - head < size)
                    {
                        Continue(output);
                        return Framed.Incomplete;
                    }
                    ReadOnlySequence<byte> body = buffer.Slice(head, size);
                    request.Body = body.IsSingleSegment ? body.First : Copy(body);
                    length = head + size;
                    return Framed.Complete;

                case BodyFraming.Chunked:
                    return Dechunk(buffer.Slice(head), head, output, out length, out refusal);

                default:
                    refusal = 400;
                    return Framed.Refused;
            }
        }
        catch (HttpParseException e)
        {
            refusal = e.StatusCode;
            return Framed.Refused;
        }
    }

    /// <summary>Decodes a chunked body that has arrived whole; one still arriving is decoded again, from its start, when more comes.</summary>
    private Framed Dechunk(ReadOnlySequence<byte> chunked, int head, PipeWriter output, out long length, out int refusal)
    {
        length = 0;
        refusal = 0;
        long max = _app.Options.MaxRequestBodySize;
        var decoder = new ChunkedBodyStream(_app.Options.Limits);
        ReadOnlySequence<byte> rest = chunked;
        int written = 0;
        while (true)
        {
            ChunkResult result = decoder.TryReadChunk(in rest, out long used, out ReadOnlySequence<byte> data);
            if (result == ChunkResult.NeedMoreData)
            {
                // Tiny chunks carry more framing than data: what waits in the pipe is held to twice the limit too.
                if (chunked.Length > 2 * max + 64 * 1024)
                {
                    refusal = 413;
                    return Framed.Refused;
                }
                Continue(output);
                return Framed.Incomplete;
            }
            if (result == ChunkResult.Chunk)
            {
                if (written + data.Length > max)
                {
                    refusal = 413;
                    return Framed.Refused;
                }
                Reserve(written, written + (int)data.Length);
                data.CopyTo(_body.AsSpan(written));
                written += (int)data.Length;
            }
            rest = rest.Slice(used);
            if (result == ChunkResult.Completed)
            {
                break;
            }
        }

        _context.Request.Body = written == 0 ? default : _body.AsMemory(0, written);
        length = head + (chunked.Length - rest.Length);
        return Framed.Complete;
    }

    /// <summary>Runs the request and stages its answer; true when the connection ends after it.</summary>
    private async ValueTask<bool> RunAsync(PipeWriter output)
    {
        HttpContext context = _context;
        try
        {
            ValueTask pending = _app.Pipeline(context);
            if (pending.IsCompletedSuccessfully)
            {
                pending.GetAwaiter().GetResult();
            }
            else
            {
                // The answers staged before this one go out while it waits.
                if (output.UnflushedBytes > 0)
                {
                    await output.FlushAsync();
                }
                await pending;
            }
        }
        catch (Exception e)
        {
            context.Response.Discard();
            if (e is HttpStatusException status)
            {
                context.Response.StatusCode = status.StatusCode;
            }
            else
            {
                context.Response.StatusCode = 500;
                _app.ReportError(e);
            }
        }

        bool close = WriteResponse(output);
        context.Reset();
        return close;
    }

    private bool WriteResponse(PipeWriter output)
    {
        HttpRequest request = _context.Request;
        HttpResponse response = _context.Response;
        bool keepAlive = KeepAlive(request) && !response.CloseRequested;
        int status = response.StatusCode;
        bool hasBody = status >= 200 && status != 204 && status != 304;

        output.Write(StatusLines.For(status));
        if (response.ContentType is { } contentType)
        {
            WriteField(output, "Content-Type", contentType);
        }
        foreach (KeyValuePair<string, string> field in response.Headers)
        {
            WriteField(output, field.Key, field.Value);
        }
        if (hasBody)
        {
            output.Write("Content-Length: "u8);
            Span<byte> digits = output.GetSpan(20);
            response.Body.Length.TryFormat(digits, out int n);
            output.Advance(n);
            output.Write("\r\n"u8);
        }
        output.Write(DateHeader.Current);
        if (!keepAlive)
        {
            output.Write("Connection: close\r\n"u8);
        }
        else if (request.IsHttp10)
        {
            output.Write("Connection: keep-alive\r\n"u8);
        }
        output.Write("\r\n"u8);

        if (hasBody && !request.MethodBytes.SequenceEqual("HEAD"u8))
        {
            output.Write(response.Body);
        }
        return !keepAlive;
    }

    private static void WriteRefusal(PipeWriter output, int status)
    {
        output.Write(StatusLines.For(status));
        output.Write("Content-Length: 0\r\n"u8);
        output.Write(DateHeader.Current);
        output.Write("Connection: close\r\n\r\n"u8);
    }

    private static void WriteField(PipeWriter output, string name, string value)
    {
        Span<byte> span = output.GetSpan(name.Length + value.Length + 4);
        int n = System.Text.Encoding.Latin1.GetBytes(name, span);
        span[n++] = (byte)':';
        span[n++] = (byte)' ';
        n += System.Text.Encoding.Latin1.GetBytes(value, span[n..]);
        span[n++] = (byte)'\r';
        span[n++] = (byte)'\n';
        output.Advance(n);
    }

    /// <summary>HTTP/1.1 keeps the connection unless asked to close it; HTTP/1.0 closes it unless asked to keep it.</summary>
    private static bool KeepAlive(HttpRequest request)
    {
        if (!request.Headers.TryGet("Connection"u8, out ReadOnlySpan<byte> value))
        {
            return !request.IsHttp10;
        }
        if (HasToken(value, "close"u8))
        {
            return false;
        }
        return !request.IsHttp10 || HasToken(value, "keep-alive"u8);
    }

    private static bool HasToken(ReadOnlySpan<byte> list, ReadOnlySpan<byte> token)
    {
        foreach (Range range in list.Split((byte)','))
        {
            if (System.Text.Ascii.EqualsIgnoreCase(list[range].Trim(" \t"u8), token))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Asks for the body of a request that waits for a 100 (Continue) before sending it, once.</summary>
    private void Continue(PipeWriter output)
    {
        HttpRequest request = _context.Request;
        if (!_continueSent && !request.IsHttp10 &&
            request.Headers.TryGet("Expect"u8, out ReadOnlySpan<byte> expect) &&
            System.Text.Ascii.EqualsIgnoreCase(expect.Trim(" \t"u8), "100-continue"u8))
        {
            output.Write("HTTP/1.1 100 Continue\r\n\r\n"u8);
            _continueSent = true;
        }
    }

    private ReadOnlyMemory<byte> Copy(ReadOnlySequence<byte> body)
    {
        Reserve(0, (int)body.Length);
        body.CopyTo(_body);
        return _body.AsMemory(0, (int)body.Length);
    }

    /// <summary>Room for <paramref name="needed"/> bytes of body, keeping the first <paramref name="kept"/>.</summary>
    private void Reserve(int kept, int needed)
    {
        if (_body is not null && _body.Length >= needed)
        {
            return;
        }

        byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(needed, (_body?.Length ?? 0) * 2));
        if (_body is not null)
        {
            _body.AsSpan(0, kept).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_body);
        }
        _body = larger;
    }

    private void ReturnBody()
    {
        if (_body is not null)
        {
            ArrayPool<byte>.Shared.Return(_body);
            _body = null;
        }
    }
}
