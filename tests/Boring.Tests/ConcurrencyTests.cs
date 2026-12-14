using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Boring.Utils;

namespace Boring.Tests;

internal static class ConcurrencyTests
{
    public static void Register(Runner runner)
    {
        runner.Test("blocking: a handler asleep for 3 s holds up none of the other connections", () =>
        {
            Server server = Servers.Start(EchoUnless("sleep", static () => Thread.Sleep(3000)));
            HeldUpByNobody(server, "sleep");
        });

        runner.Test("spinning: a handler computing for 3 s holds up none of the other connections", () =>
        {
            Server server = Servers.Start(EchoUnless("spin", static () =>
            {
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 3000)
                {
                }
            }));
            HeldUpByNobody(server, "spin");
        });

        runner.Test("duplex: a read and a flush wait at the same time on different threads, and both finish", () =>
        {
            const int Down = 16 << 20, Up = 1 << 20, Piece = 64 * 1024;
            var uploaded = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                Task writer = Task.Run(async () =>
                {
                    for (int sent = 0; sent < Down; sent += Piece)
                    {
                        Fill(connection.GetSpan(Piece)[..Piece], sent);
                        connection.Advance(Piece);
                        await connection.FlushAsync();
                    }
                });

                long total = 0;
                while (total < Up)
                {
                    RecvSnapshot snapshot = await connection.ReadAsync();
                    total += LifetimeTests.Drop(connection, snapshot);
                    if (snapshot.IsClosed)
                    {
                        break;
                    }
                }
                uploaded.SetResult(total);
                await writer;
            });

            using Socket socket = Client.Connect(server);
            Thread.Sleep(300);   // the server's flushes fill the socket and wait, while its read waits too
            var uploader = new Background(() =>
            {
                var piece = new byte[Piece];
                for (int sent = 0; sent < Up; sent += Piece)
                {
                    socket.Send(piece);
                }
            });

            byte[] down = Client.ReadExactly(socket, Down);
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

        runner.Test("churn: 4,000 short connections beside 8 long ones, and none gets another's bytes", () =>
        {
            Server server = Servers.Start(Handlers.Echo);
            using var done = new CancellationTokenSource();
            List<Background> longOnes = [.. Enumerable.Range(0, 8).Select(id => new Background(() =>
            {
                using Socket socket = Client.Connect(server);
                var random = new Random(id);
                var message = new byte[512];
                var answer = new byte[512];
                while (!done.IsCancellationRequested)
                {
                    random.NextBytes(message);
                    socket.Send(message);
                    Client.ReadExactly(socket, answer);
                    Check.True(answer.AsSpan().SequenceEqual(message), $"long client {id} got bytes that aren't its own");
                }
            }))];

            Threads.Run(8, id =>
            {
                var message = new byte[64];
                var answer = new byte[64];
                for (int i = 0; i < 500; i++)
                {
                    using Socket socket = Client.Connect(server);
                    BitConverter.TryWriteBytes(message, id);
                    BitConverter.TryWriteBytes(message.AsSpan(4), i);
                    socket.Send(message);
                    Client.ReadExactly(socket, answer);
                    Check.True(answer.AsSpan().SequenceEqual(message), $"short client {id}/{i} got bytes that aren't its own");
                }
            }, timeoutMs: 60_000);

            done.Cancel();
            foreach (Background longOne in longOnes)
            {
                longOne.Join();
            }
            Check.Eventually(() => server.ConnectionCount == 0, "connections were never released");

            // The table grows with the peak of live connections. Once all are released, connections made one at a time
            // must get a freed slot.
            int slots = server.Reactors[0].SlotsUsed;
            for (int i = 0; i < 100; i++)
            {
                using (Socket socket = Client.Connect(server))
                {
                    socket.Send("x"u8);
                    Client.ReadExactly(socket, 1);
                }
                Check.Eventually(() => server.ConnectionCount == 0, $"connection {i} was never released");
            }
            Check.Equal(slots, server.Reactors[0].SlotsUsed, "slots after 100 more connections, one at a time");
        }, timeoutMs: 90_000);

        runner.Test("reactors: 4 reactors share one port, and connections land on more than one", () =>
        {
            Server server = Servers.Start(Handlers.Echo, reactors: 4);
            List<Socket> sockets = [.. Enumerable.Range(0, 64).Select(_ => Client.Connect(server))];
            foreach (Socket socket in sockets)
            {
                socket.Send("hi"u8);
                Client.ReadExactly(socket, 2);
                socket.Dispose();
            }

            int accepting = server.Reactors.Count(r => Volatile.Read(ref r.Accepted) > 0);
            Check.True(accepting >= 2, $"only {accepting} of 4 reactors accepted any of 64 connections");
        });

        runner.Test("ports: ExtraPorts are served by the same handler, and ListenerPort says which one", () =>
        {
            Server server = Servers.Start(async connection =>
            {
                connection.Write(Encoding.ASCII.GetBytes($"{connection.ListenerPort}\n"));
                await connection.FlushAsync();
            }, reactors: 2, extraPorts: [0]);

            Check.Equal(2, server.Ports.Count, "ports listened on");
            foreach (ushort port in server.Ports)
            {
                using Socket socket = Client.Connect(port);
                string answer = Encoding.ASCII.GetString(Client.ReadExactly(socket, port.ToString().Length + 1));
                Check.Equal($"{port}\n", answer, $"the listener port reported on {port}");
            }
        });

        runner.Test("foreign awaits: a handler that goes off to Task.Delay and Task.Run between reads keeps working", () =>
        {
            Server server = Servers.Start(async connection =>
            {
                while (true)
                {
                    RecvSnapshot snapshot = await connection.ReadAsync();
                    await Task.Delay(1);
                    await Task.Run(static () => { });
                    while (connection.TryGetItem(snapshot, out SpscRecvRing.Item item))
                    {
                        connection.Write(item.AsSpan());
                        connection.ReturnBuffer(in item);
                    }
                    await connection.FlushAsync();
                    if (snapshot.IsClosed)
                    {
                        return;
                    }
                }
            });

            using Socket socket = Client.Connect(server);
            for (int i = 0; i < 200; i++)
            {
                socket.Send("abcd"u8);
                Check.Equal("abcd", Encoding.ASCII.GetString(Client.ReadExactly(socket, 4)), $"round trip {i}");
            }
        });
    }

    // Echoes, except that a read starting with the word first runs the stall, on the handler's own thread.
    private static Func<TcpConnection, Task> EchoUnless(string word, Action stall) => async connection =>
    {
        byte[] trigger = Encoding.ASCII.GetBytes(word);
        while (true)
        {
            RecvSnapshot snapshot = await connection.ReadAsync();
            while (connection.TryGetItem(snapshot, out SpscRecvRing.Item item))
            {
                if (item.AsSpan().StartsWith(trigger))
                {
                    stall();
                }
                connection.Write(item.AsSpan());
                connection.ReturnBuffer(in item);
            }
            await connection.FlushAsync();
            if (snapshot.IsClosed)
            {
                return;
            }
        }
    };

    // One connection stalls its handler; 20 others make 10 round trips each, and must be done long before the stall is.
    private static void HeldUpByNobody(Server server, string word)
    {
        using Socket stalled = Client.Connect(server);
        stalled.Send(Encoding.ASCII.GetBytes(word));
        Thread.Sleep(100);   // the stall has begun

        var clock = Stopwatch.StartNew();
        Threads.Run(20, _ =>
        {
            using Socket socket = Client.Connect(server);
            for (int i = 0; i < 10; i++)
            {
                socket.Send("ping"u8);
                Client.ReadExactly(socket, 4);
            }
        });
        Check.True(clock.ElapsedMilliseconds < 1500, $"the others took {clock.ElapsedMilliseconds} ms: the stalled handler held them up");
        Check.Equal(word, Encoding.ASCII.GetString(Client.ReadExactly(stalled, word.Length)), "the stalled connection's own answer");
    }

    private static void Fill(Span<byte> into, int offset)
    {
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = (byte)((offset + i) % 251);
        }
    }
}
