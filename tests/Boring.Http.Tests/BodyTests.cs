using System.Text;
using Glyph11.Parser;

namespace Boring.Http.Tests;

internal static class BodyTests
{
    public static void Register(Runner runner)
    {
        runner.Test("bodies: Content-Length and chunked bodies arrive whole, in one write, byte by byte, and head apart from body", () =>
        {
            HttpApp app = Apps.Start(a => a.MapPost("/echo", ctx => ctx.Response.Bytes(ctx.Request.Body.Span, "application/octet-stream")));
            string[] requests =
            [
                "POST /echo HTTP/1.1\r\nHost: test\r\nContent-Length: 11\r\n\r\nhello world",
                "POST /echo HTTP/1.1\r\nhost: test\r\ncontent-length: 11\r\n\r\nhello world",
                "POST /echo HTTP/1.1\r\nHost: test\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n1;ext=1\r\n \r\n5\r\nworld\r\n0\r\nTrailer: x\r\n\r\n",
            ];
            foreach (string request in requests)
            {
                using Http whole = Http.Connect(app);
                whole.Send(request);
                Check.Equal("hello world", whole.Read().Text, "in one write");

                using Http bytes = Http.Connect(app);
                foreach (byte b in Encoding.ASCII.GetBytes(request))
                {
                    bytes.Send([b]);
                    Thread.Sleep(1);
                }
                Check.Equal("hello world", bytes.Read().Text, "byte by byte");

                using Http split = Http.Connect(app);
                int bodyAt = request.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                split.Send(request[..bodyAt]);
                Thread.Sleep(30);
                split.Send(request[bodyAt..]);
                Check.Equal("hello world", split.Read().Text, "head, then body");
            }
        });

        runner.Test("bodies: 1 MiB comes back whole, by Content-Length and in 1 KiB chunks", () =>
        {
            HttpApp app = Apps.Start(a => a.MapPost("/echo", ctx => ctx.Response.Bytes(ctx.Request.Body.Span, "application/octet-stream")));
            byte[] body = new byte[1024 * 1024];
            new Random(7).NextBytes(body);
            using Http http = Http.Connect(app);

            http.Send([.. Encoding.ASCII.GetBytes($"POST /echo HTTP/1.1\r\nHost: test\r\nContent-Length: {body.Length}\r\n\r\n"), .. body]);
            Check.True(http.Read().Body.AsSpan().SequenceEqual(body), "by Content-Length");

            var chunked = new List<byte>(Encoding.ASCII.GetBytes("POST /echo HTTP/1.1\r\nHost: test\r\nTransfer-Encoding: chunked\r\n\r\n"));
            for (int i = 0; i < body.Length; i += 1024)
            {
                chunked.AddRange(Encoding.ASCII.GetBytes("400\r\n"));
                chunked.AddRange(body.AsSpan(i, 1024).ToArray());
                chunked.AddRange("\r\n"u8.ToArray());
            }
            chunked.AddRange("0\r\n\r\n"u8.ToArray());
            http.Send([.. chunked]);
            Check.True(http.Read().Body.AsSpan().SequenceEqual(body), "chunked");
        });

        runner.Test("bodies: Expect: 100-continue gets a 100 before the body, and a body over the limit a 413 instead", () =>
        {
            HttpApp app = Apps.Start(a => a.MapPost("/echo", ctx => ctx.Response.Bytes(ctx.Request.Body.Span, "text/plain")), maxBody: 1000);
            using Http http = Http.Connect(app);
            http.Send("POST /echo HTTP/1.1\r\nHost: test\r\nContent-Length: 5\r\nExpect: 100-continue\r\n\r\n");
            Check.Equal(100, http.Read().Status, "the interim answer");
            http.Send("hello");
            Check.Equal("hello", http.Read().Text, "the answer");

            using Http large = Http.Connect(app);
            large.Send("POST /echo HTTP/1.1\r\nHost: test\r\nContent-Length: 1001\r\nExpect: 100-continue\r\n\r\n");
            Check.Equal(413, large.Read().Status, "the refusal, without a 100 before it");
            Check.True(large.SeesEnd(), "the connection ends");
        });

        runner.Test("bodies: over the limit is a 413 that ends the connection, by Content-Length and by what chunks add up to", () =>
        {
            HttpApp app = Apps.Start(a => a.MapPost("/echo", ctx => ctx.Response.Bytes(ctx.Request.Body.Span, "text/plain")), maxBody: 1000);
            using Http declared = Http.Connect(app);
            declared.Send("POST /echo HTTP/1.1\r\nHost: test\r\nContent-Length: 5000\r\n\r\n");
            Check.Equal(413, declared.Read().Status, "a Content-Length over it, before any of the body");
            Check.True(declared.SeesEnd(), "the connection ends");

            using Http chunked = Http.Connect(app);
            chunked.Send("POST /echo HTTP/1.1\r\nHost: test\r\nTransfer-Encoding: chunked\r\n\r\n" +
                         string.Concat(Enumerable.Repeat("100\r\n" + new string('x', 256) + "\r\n", 4)));
            Check.Equal(413, chunked.Read().Status, "chunks past it");
            Check.True(chunked.SeesEnd(), "the connection ends");

            using Http within = Http.Connect(app);
            within.Send("POST /echo HTTP/1.1\r\nHost: test\r\nContent-Length: 1000\r\n\r\n" + new string('y', 1000));
            Check.Equal(1000, within.Read().Body.Length, "the limit itself is accepted");
        });

        runner.Test("bodies: a header block over the limit is a 431, and a malformed request a 400, each ending the connection", () =>
        {
            HttpApp app = Apps.Start(a => a.MapGet("/", ctx => ctx.Response.Text("ok")),
                limits: ParserLimits.Default with { MaxTotalHeaderBytes = 4096 });
            using Http endless = Http.Connect(app);
            endless.Send("GET / HTTP/1.1\r\nHost: test\r\nX-Long: " + new string('a', 8000));
            Check.Equal(431, endless.Read().Status, "a head that never ends");
            Check.True(endless.SeesEnd(), "the connection ends");

            foreach (string bad in new[]
            {
                "GET / HTTP/1.1\r\nHost: test\r\nNo colon here\r\n\r\n",
                "GET / HTTP/1.1\r\nHost: test\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n",
                "GET / HTTP/1.1\r\nHost: test\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\n",
                "POST / HTTP/1.1\r\nHost: test\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\nhello\r\n0\r\n\r\n",
            })
            {
                using Http http = Http.Connect(app);
                http.Send(bad);
                Check.Equal(400, http.Read().Status, bad.Split("\r\n")[2]);
                Check.True(http.SeesEnd(), "the connection ends");
            }
        });
    }
}
