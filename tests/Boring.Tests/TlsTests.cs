using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Boring.Tls;
using Boring.Utils;
using TlsSession = Boring.Tls.TlsSession;

namespace Boring.Tests;

internal static class TlsTests
{
    private static readonly Lazy<Certificates.Issued> s_localhost = new(() => Certificates.SelfSigned("localhost"));

    public static void Register(Runner runner)
    {
        runner.Test("tls: 16 clients each echo 256 KiB through TlsConnectionDualPipe", () =>
        {
            Server server = StartTls(tls => TlsEcho(tls));
            Threads.Run(16, id =>
            {
                using SslStream ssl = Client.ConnectTls(server);
                var payload = new byte[256 * 1024];
                new Random(id).NextBytes(payload);
                var sender = new Background(() =>
                {
                    for (int sent = 0; sent < payload.Length; sent += 16 * 1024)
                    {
                        ssl.Write(payload, sent, Math.Min(16 * 1024, payload.Length - sent));
                    }
                });
                byte[] echoed = Client.ReadExactly(ssl, payload.Length);
                sender.Join();
                Check.True(echoed.AsSpan().SequenceEqual(payload), $"client {id} got different bytes back");
            });
        });

        runner.Test("tls: ALPN picks the server's first protocol the client also offers", () =>
        {
            var negotiated = new ConcurrentQueue<string?>();
            Server server = StartTls(tls => TlsEcho(tls, s => negotiated.Enqueue(s.NegotiatedAlpn)), Options(o => o with { Alpn = ["h2", "http/1.1"] }));

            using (SslStream both = Client.ConnectTls(server, alpn: ["http/1.1", "h2"]))
            {
                Check.Equal("h2", both.NegotiatedApplicationProtocol.ToString(), "offering both");
            }
            using (SslStream one = Client.ConnectTls(server, alpn: ["http/1.1"]))
            {
                Check.Equal("http/1.1", one.NegotiatedApplicationProtocol.ToString(), "offering http/1.1 alone");
            }
            Check.Eventually(() => negotiated.Count == 2, "the handlers never saw both handshakes");
            Check.Equal("h2,http/1.1", string.Join(",", negotiated), "what the sessions report");
        });

        runner.Test("tls: SNI answers a named host with its own certificate, and anyone else with the default", () =>
        {
            Certificates.Issued other = Certificates.SelfSigned("other.test");
            Server server = StartTls(tls => TlsEcho(tls), Options(o => o with
            {
                CertificatesByHost = new Dictionary<string, TlsCertificate>
                {
                    ["other.test"] = new() { CertificatePem = other.CertificatePem, KeyPem = other.KeyPem },
                },
            }));

            string? SubjectFor(string host)
            {
                X509Certificate? shown = null;
                using SslStream ssl = Client.ConnectTls(server, host, seen: certificate => shown = certificate);
                return shown?.Subject;
            }

            Check.Equal("CN=other.test", SubjectFor("other.test"), "the named host's certificate");
            Check.Equal("CN=other.test", SubjectFor("OTHER.test"), "the named host, asked in capitals");
            Check.Equal("CN=localhost", SubjectFor("localhost"), "the default's");
            Check.Equal("CN=localhost", SubjectFor("unknown.test"), "an unknown name's");
        });

        runner.Test("tls: mutual TLS accepts a client the CA issued and names it, and refuses one with no certificate", () =>
        {
            Certificates.Issued authority = Certificates.SelfSigned("Boring Test CA", authority: true);
            X509Certificate2 clientCertificate = Certificates.IssueClient(authority, "client-one");
            var names = new ConcurrentQueue<string?>();
            Server server = StartTls(tls => TlsEcho(tls, s => names.Enqueue(s.PeerCommonName)), Options(o => o with
            {
                ClientCaPem = authority.CertificatePem,
                RequireClientCertificate = true,
            }));

            using (SslStream accepted = Client.ConnectTls(server, clientCertificate: clientCertificate))
            {
                accepted.Write("hi"u8);
                Check.Equal("hi", Encoding.ASCII.GetString(Client.ReadExactly(accepted, 2)), "the echo");
            }
            Check.Eventually(() => names.Count == 1, "the handler never saw the client");
            Check.Equal("client-one", names.First(), "the client's common name");

            bool refused;
            try
            {
                using SslStream anonymous = Client.ConnectTls(server);
                anonymous.Write("hi"u8);
                refused = anonymous.Read(new byte[2]) <= 0;   // TLS 1.3 refuses after the client's Finished
            }
            catch (Exception e) when (e is IOException or AuthenticationException)
            {
                refused = true;
            }
            Check.True(refused, "a client without a certificate was served");
            Servers.TakeErrors();
        });

        runner.Test("tls: completing the writer sends what was written, then a close_notify, then the FIN", () =>
        {
            Server server = StartTls(tls => WriteThenComplete(tls, "bye", fault: null));
            using var client = new StrictTlsClient(server);
            (byte[] data, bool closeNotify) = client.ReadToEnd();
            Check.Equal("bye", Encoding.ASCII.GetString(data), "what came before the end");
            Check.True(closeNotify, "the stream ended without a close_notify");
        });

        runner.Test("tls: a faulted completion sends no close_notify, so a cut answer isn't certified whole", () =>
        {
            Server server = StartTls(tls => WriteThenComplete(tls, "partial", fault: new InvalidOperationException("cut")));
            using var client = new StrictTlsClient(server);
            (byte[] data, bool closeNotify) = client.ReadToEnd();
            Check.Equal("", Encoding.ASCII.GetString(data), "what a faulted completion sent");
            Check.True(!closeNotify, "a faulted completion sent a close_notify");
        });

        runner.Test("tls: a client that half-closes after its request still gets all of the answer, then the close_notify", () =>
        {
            const int Answer = 8 << 20;
            Server server = StartTls(tls => async connection =>
            {
                TlsSession session = await tls.AcceptAsync(connection);
                await using var pipe = new TlsConnectionDualPipe(connection, session);
                ReadResult request = await pipe.Input.ReadAsync();
                pipe.Input.AdvanceTo(request.Buffer.End);
                pipe.Output.GetSpan(Answer)[..Answer].Fill((byte)'t');
                pipe.Output.Advance(Answer);
            });   // the pipe's disposal ends the writing: most of the answer and the close_notify go after the return

            using var client = new StrictTlsClient(Client.ConnectSmallWindow(server));
            client.Write("request"u8);
            Thread.Sleep(100);
            client.ShutdownSend();
            Thread.Sleep(300);
            (byte[] data, bool closeNotify) = client.ReadToEnd();
            Check.Equal(Answer, data.Length, "bytes of the answer");
            Check.True(data.AsSpan().IndexOfAnyExcept((byte)'t') < 0, "the answer arrived damaged");
            Check.True(closeNotify, "the stream ended without a close_notify");
        });

        runner.Test("ktls: completing the writer sends the kernel's close_notify after what was written", () =>
        {
            RequireKtls();
            Server server = StartTls(tls => WriteThenComplete(tls, "bye", fault: null), Options(o => o with { KernelTx = true }));
            using var client = new StrictTlsClient(server);
            (byte[] data, bool closeNotify) = client.ReadToEnd();
            Check.Equal("bye", Encoding.ASCII.GetString(data), "what came before the end");
            Check.True(closeNotify, "the stream ended without a close_notify");
        });

        runner.Test("tls: the client's close_notify ends the server's reader, and TlsSession.Closed says so", () =>
        {
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = StartTls(tls => async connection =>
            {
                TlsSession session = await tls.AcceptAsync(connection);
                await using var pipe = new TlsConnectionDualPipe(connection, session);
                await Drain(pipe.Input);
                closed.SetResult(session.Closed);
            });

            using SslStream ssl = Client.ConnectTls(server);
            ssl.Write("x"u8);
            ssl.ShutdownAsync().GetAwaiter().GetResult();
            Check.True(closed.Task.Wait(5000), "the server's reader never ended");
            Check.True(closed.Task.Result, "the session didn't report the close_notify");
        });

        runner.Test("tls: a client that says nothing is closed after HandshakeTimeoutMs", () =>
        {
            var failed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = StartTls(tls => async connection =>
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    await tls.AcceptAsync(connection);
                    failed.SetResult(-1);
                }
                catch (IOException)
                {
                    failed.SetResult(clock.ElapsedMilliseconds);
                }
            }, Options(o => o with { HandshakeTimeoutMs = 300 }));

            using Socket silent = Client.Connect(server);
            Check.True(failed.Task.Wait(5000), "the handshake never failed");
            long ms = failed.Task.Result;
            Check.True(ms >= 250 && ms < 2000, $"the handshake failed after {ms} ms, for a 300 ms timeout");
            Check.True(Client.SeesEnd(silent), "the client never saw the end");
        });

        runner.Test("tls: a read and a flush on different threads share one session (16 MiB down, 1 MiB up)", () =>
        {
            const int Down = 16 << 20, Up = 1 << 20, Piece = 64 * 1024;
            var uploaded = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = StartTls(tls => async connection =>
            {
                TlsSession session = await tls.AcceptAsync(connection);
                await using var pipe = new TlsConnectionDualPipe(connection, session);
                Task writer = Task.Run(async () =>
                {
                    for (int sent = 0; sent < Down; sent += Piece)
                    {
                        Fill(pipe.Output.GetSpan(Piece)[..Piece], sent);
                        pipe.Output.Advance(Piece);
                        await pipe.Output.FlushAsync();
                    }
                });

                long total = 0;
                while (total < Up)
                {
                    ReadResult result = await pipe.Input.ReadAsync();
                    total += result.Buffer.Length;
                    pipe.Input.AdvanceTo(result.Buffer.End);
                    if (result.IsCompleted)
                    {
                        break;
                    }
                }
                uploaded.SetResult(total);
                await writer;
            });

            using SslStream ssl = Client.ConnectTls(server);
            Thread.Sleep(300);
            var uploader = new Background(() =>
            {
                var piece = new byte[Piece];
                for (int sent = 0; sent < Up; sent += Piece)
                {
                    ssl.Write(piece);
                }
            });

            byte[] down = Client.ReadExactly(ssl, Down);
            uploader.Join();
            for (int i = 0; i < Down; i++)
            {
                if (down[i] != (byte)(i % 251))
                {
                    throw new Exception($"byte {i} of the download is wrong");
                }
            }
            Check.True(uploaded.Task.Wait(5000), "the handler never read the whole upload");
            Check.Equal((long)Up, uploaded.Task.Result, "bytes uploaded");
        });

        runner.Test("tls: TlsSession.Decrypt and Write serve a connection without the pipes", () =>
        {
            Server server = StartTls(tls => async connection =>
            {
                using TlsSession session = await tls.AcceptAsync(connection);

                // The client's first message can arrive with its Finished, and then the handshake decrypted it.
                session.Write(connection, session.DrainPlaintext());
                await connection.FlushAsync();
                while (true)
                {
                    RecvSnapshot snapshot = await connection.ReadAsync();
                    while (connection.TryGetItem(snapshot, out SpscRecvRing.Item item))
                    {
                        EchoDecrypted(session, connection, item);
                        connection.ReturnBuffer(in item);
                    }
                    await connection.FlushAsync();
                    if (snapshot.IsClosed || session.Closed)
                    {
                        return;
                    }
                }
            });

            using SslStream ssl = Client.ConnectTls(server);
            for (int i = 0; i < 100; i++)
            {
                ssl.Write(Encoding.ASCII.GetBytes($"message {i:D3}"));
                Check.Equal($"message {i:D3}", Encoding.ASCII.GetString(Client.ReadExactly(ssl, 11)), $"round trip {i}");
            }
        });

        runner.Test("ktls: with KernelTx and KernelRx the kernel encrypts and decrypts, and 1 MiB echoes intact", () =>
        {
            RequireKtls();
            var modes = new ConcurrentQueue<(bool Tx, bool Rx)>();
            Server server = StartTls(tls => TlsEcho(tls, s => modes.Enqueue((s.KernelTx, s.KernelRx))), Options(o => o with
            {
                KernelTx = true,
                KernelRx = true,
            }));

            using SslStream ssl = Client.ConnectTls(server);
            var payload = new byte[1 << 20];
            new Random(5).NextBytes(payload);
            var sender = new Background(() => ssl.Write(payload));
            byte[] echoed = Client.ReadExactly(ssl, payload.Length);
            sender.Join();
            Check.True(echoed.AsSpan().SequenceEqual(payload), "the echo came back different");
            Check.True(modes.TryPeek(out var mode) && mode.Tx && mode.Rx, $"the session's kernel offload: {mode}");
            ssl.ShutdownAsync().GetAwaiter().GetResult();
        });
    }

    private static TlsOptions Options(Func<TlsOptionsRecord, TlsOptionsRecord> change)
    {
        Certificates.Issued localhost = s_localhost.Value;
        TlsOptionsRecord record = change(new TlsOptionsRecord(localhost.CertificatePem, localhost.KeyPem));
        return new TlsOptions
        {
            CertificatePem = record.CertificatePem,
            KeyPem = record.KeyPem,
            Alpn = record.Alpn,
            CertificatesByHost = record.CertificatesByHost,
            ClientCaPem = record.ClientCaPem,
            RequireClientCertificate = record.RequireClientCertificate,
            HandshakeTimeoutMs = record.HandshakeTimeoutMs,
            KernelTx = record.KernelTx,
            KernelRx = record.KernelRx,
        };
    }

    // TlsOptions has init-only properties; a record lets a test change one of them in a line.
    private sealed record TlsOptionsRecord(string CertificatePem, string KeyPem)
    {
        public string[] Alpn { get; init; } = ["http/1.1"];
        public IReadOnlyDictionary<string, TlsCertificate>? CertificatesByHost { get; init; }
        public string? ClientCaPem { get; init; }
        public bool RequireClientCertificate { get; init; }
        public int HandshakeTimeoutMs { get; init; } = 10_000;
        public bool KernelTx { get; init; }
        public bool KernelRx { get; init; }
    }

    private static Server StartTls(Func<TlsService, Func<TcpConnection, Task>> handler, TlsOptions? options = null)
    {
        TlsService tls = TlsService.Start(options ?? Options(o => o));
        Server server = Servers.Start(handler(tls));
        Servers.AfterStop(tls.Dispose);
        return server;
    }

    private static Func<TcpConnection, Task> TlsEcho(TlsService tls, Action<TlsSession>? onSession = null) => async connection =>
    {
        TlsSession session;
        try
        {
            session = await tls.AcceptAsync(connection);
        }
        catch (IOException)
        {
            return;   // a refused handshake ends the connection
        }

        onSession?.Invoke(session);
        await using var pipe = new TlsConnectionDualPipe(connection, session);
        await Handlers.EchoThrough(pipe.Input, pipe.Output);
    };

    private static void RequireKtls()
    {
        try
        {
            Ktls.EnsureAvailable();
        }
        catch (IOException e)
        {
            throw new SkipException(e.Message);
        }
    }

    // Writes the text, completes the writer (faulted or not) without a flush, and waits for the client's end.
    private static Func<TcpConnection, Task> WriteThenComplete(TlsService tls, string text, Exception? fault) => async connection =>
    {
        TlsSession session = await tls.AcceptAsync(connection);
        await using var pipe = new TlsConnectionDualPipe(connection, session);
        pipe.Output.Write(Encoding.ASCII.GetBytes(text));
        pipe.Output.Complete(fault);
        await Drain(pipe.Input);
    };

    private static async Task Drain(PipeReader input)
    {
        while (true)
        {
            ReadResult result = await input.ReadAsync();
            input.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                return;
            }
        }
    }

    private static unsafe void EchoDecrypted(TlsSession session, TcpConnection connection, in SpscRecvRing.Item item)
    {
        session.Write(connection, session.Decrypt(item.Ptr, item.Len));
    }

    private static void Fill(Span<byte> into, int offset)
    {
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = (byte)((offset + i) % 251);
        }
    }
}
