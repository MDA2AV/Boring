using System.Net;
using System.Net.Sockets;

namespace Boring.Http.Tests;

internal static class TlsTests
{
    public static void Register(Runner runner)
    {
        runner.Test("tls: the TLS port serves the same routes over BoringSSL, ALPN http/1.1, kept alive and pipelined", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.MapGet("/", ctx => ctx.Response.Text(ctx.IsTls ? "tls" : "plain"));
                a.MapPost("/echo", ctx => ctx.Response.Bytes(ctx.Request.Body.Span, "application/octet-stream"));
            }, tls: Certificates.SelfSigned());

            using Http tls = Http.ConnectTls(app);
            Check.Equal("tls", tls.Get("/").Text, "over TLS");
            byte[] body = new byte[100_000];
            new Random(3).NextBytes(body);
            tls.Send([.. System.Text.Encoding.ASCII.GetBytes($"POST /echo HTTP/1.1\r\nHost: test\r\nContent-Length: {body.Length}\r\n\r\n"), .. body]);
            Check.True(tls.Read().Body.AsSpan().SequenceEqual(body), "100 KB echoed");
            tls.Send("GET / HTTP/1.1\r\nHost: test\r\n\r\nGET / HTTP/1.1\r\nHost: test\r\n\r\n");
            Check.Equal("tls", tls.Read().Text, "pipelined, first");
            Check.Equal("tls", tls.Read().Text, "pipelined, second");

            using Http plain = Http.Connect(app);
            Check.Equal("plain", plain.Get("/").Text, "the plain port beside it");
        });

        runner.Test("tls: a handshake that fails is no error, and the app serves on", () =>
        {
            HttpApp app = Apps.Start(a => a.MapGet("/", ctx => ctx.Response.Text("ok")), tls: Certificates.SelfSigned());
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                socket.Connect(IPAddress.Loopback, app.Ports[1]);
                socket.Send("GET / HTTP/1.1\r\nHost: test\r\n\r\n"u8);
                socket.ReceiveTimeout = 5_000;
                try
                {
                    while (socket.Receive(new byte[1024]) > 0)
                    {
                    }
                }
                catch (SocketException)
                {
                }
            }
            using Http tls = Http.ConnectTls(app);
            Check.Equal("ok", tls.Get("/").Text, "a good client after it");
        });
    }
}
