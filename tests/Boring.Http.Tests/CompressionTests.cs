using System.IO.Compression;

namespace Boring.Http.Tests;

internal static class CompressionTests
{
    private static readonly string Long = string.Concat(Enumerable.Range(0, 200).Select(i => $"{{\"id\":{i},\"name\":\"item {i}\"}},"));

    public static void Register(Runner runner)
    {
        runner.Test("compression: br when accepted, gzip when only gzip is, and none without Accept-Encoding or below the minimum", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.UseCompression();
                a.MapGet("/long", ctx => ctx.Response.Bytes(System.Text.Encoding.UTF8.GetBytes(Long), "application/json"));
                a.MapGet("/short", ctx => ctx.Response.Bytes("{}"u8, "application/json"));
            });
            using Http http = Http.Connect(app);

            Response br = http.Get("/long", "Accept-Encoding: gzip, br\r\n");
            Check.Equal("br", br.Header("Content-Encoding"), "both accepted");
            Check.Equal("Accept-Encoding", br.Header("Vary"), "Vary");
            Check.Equal(Long, Decode(br.Body, "br"), "the Brotli body");

            Response gzip = http.Get("/long", "Accept-Encoding: gzip\r\n");
            Check.Equal("gzip", gzip.Header("Content-Encoding"), "gzip only");
            Check.Equal(Long, Decode(gzip.Body, "gzip"), "the gzip body");

            Response plain = http.Get("/long");
            Check.True(plain.Header("Content-Encoding") is null, "no Accept-Encoding, no Content-Encoding");
            Check.Equal(Long, plain.Text, "the plain body");

            Check.True(http.Get("/short", "Accept-Encoding: br\r\n").Header("Content-Encoding") is null, "below the minimum");
        });

        runner.Test("compression: q=0 refuses a coding, * covers one not named, and other media types go as they are", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.UseCompression();
                a.MapGet("/long", ctx => ctx.Response.Text(Long));
                a.MapGet("/binary", ctx => ctx.Response.Bytes(new byte[4096], "application/octet-stream"));
            });
            using Http http = Http.Connect(app);
            Check.Equal("gzip", http.Get("/long", "Accept-Encoding: br;q=0, gzip;q=0.5\r\n").Header("Content-Encoding"), "br refused");
            Check.True(http.Get("/long", "Accept-Encoding: br;q=0.0, gzip;q=0\r\n").Header("Content-Encoding") is null, "both refused");
            Check.Equal("br", http.Get("/long", "Accept-Encoding: *\r\n").Header("Content-Encoding"), "*");
            Check.True(http.Get("/binary", "Accept-Encoding: gzip, br\r\n").Header("Content-Encoding") is null, "octet-stream");
        });
    }

    private static string Decode(byte[] body, string coding)
    {
        using var input = new MemoryStream(body);
        using Stream decoder = coding == "br" ? new BrotliStream(input, CompressionMode.Decompress) : new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(decoder);
        return reader.ReadToEnd();
    }
}
